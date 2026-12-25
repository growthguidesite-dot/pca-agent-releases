// Wapzen queue poller (0.9.21): WhatsApp se aaya hukm Worker queue se
// utha kar usi dost ko deta hai (via=wapzen), natija wapas bhejta hai.
// Hassas kaam Worker par awaiting_approval rukta hai; yahan PC par asal
// Guardian approval card dikhta hai, approve ho to hi command queue mein
// aata hai. Code Connections page ke Wapzen dabay mein save hota hai
// (secret wapzen.pc), value kabhi screen par nahi dikhti.
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Itachi.Core;
using Itachi.Core.Guardian;
using Itachi.Core.Mind;

namespace Itachi.Service;

public static class WapzenPoll
{
    const string Base = "https://dost-wapzen-queue.pcagent-qudoos-4827.workers.dev";
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    static readonly HashSet<string> SeenApprovals = [];
    static string _warnedFor = "";

    public static async Task RunLoopAsync(Kernel k, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { await Tick(k, stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception) { /* internet ya Worker band ho to chup chaap dobara koshish */ }
            try { await Task.Delay(TimeSpan.FromSeconds(5), stop); }
            catch (OperationCanceledException) { return; }
        }
    }

    static async Task Tick(Kernel k, CancellationToken stop)
    {
        var code = k.Secrets.Get("wapzen.pc");
        if (string.IsNullOrWhiteSpace(code)) return;
        await Approvals(k, code, stop);
        var next = await Call(code, HttpMethod.Get, "/pc/next", null, stop);
        if (next == null) { Warn(k, code); return; }
        _warnedFor = "";
        if (!next.Value.TryGetProperty("command", out var cmd) || cmd.ValueKind != JsonValueKind.Object) return;
        var id = cmd.GetProperty("id").GetString() ?? "";
        var text = cmd.GetProperty("command").GetString() ?? "";
        if (id.Length == 0 || text.Length == 0) return;
        k.Show(new Scene("notice", [new Notice("WhatsApp se hukm aaya hai: " + text)], null, 10));
        var reply = await k.Assistant.Ask(text, "wapzen", speak: false, stop);
        var result = reply.Approval != null
            ? "Hassas kaam hai, PC par approval card aaya hai. Wahan approve karo to chalega."
            : reply.Text.Length > 0 ? reply.Text : "Ho gaya.";
        await Call(code, HttpMethod.Post, "/pc/result",
            new { id, status = reply.Ok || reply.Approval != null ? "done" : "failed", result }, stop);
    }

    static async Task Approvals(Kernel k, string code, CancellationToken stop)
    {
        var list = await Call(code, HttpMethod.Get, "/pc/pending-approvals", null, stop);
        if (list == null || !list.Value.TryGetProperty("approvals", out var arr) || arr.ValueKind != JsonValueKind.Array) return;
        foreach (var a in arr.EnumerateArray())
        {
            var id = a.GetProperty("id").GetString() ?? "";
            var text = a.GetProperty("command").GetString() ?? "";
            if (id.Length == 0 || !SeenApprovals.Add(id)) continue;
            var summary = "WhatsApp: " + text;
            var outcome = await k.Guardian.Run(
                new ActionRequest("command.run", new { wapzen = id, command = text }, Origin.Model, "wapzen", summary),
                summary, _ => Task.FromResult(new Outcome(true, "approved")), cancel: stop);
            if (outcome.Approval is not { } approvalId) { SeenApprovals.Remove(id); continue; }
            k.Show(new Scene("notice", [new Ask(approvalId, summary + "?", "WhatsApp se aaya hassas kaam hai. Approve karo to hi chalega, warna nahi.")], null, 90));
            _ = WatchDecision(k, code, id, approvalId, stop);
        }
    }

    static async Task WatchDecision(Kernel k, string code, string id, string approvalId, CancellationToken stop)
    {
        try
        {
            for (var i = 0; i < 120 && !stop.IsCancellationRequested; i++)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), stop);
                var status = k.Db.Scalar("SELECT status FROM approvals WHERE id=$id", new { id = approvalId }) as string;
                if (status == "approved") { await Call(code, HttpMethod.Post, "/pc/approve", new { id, decision = "approve" }, stop); return; }
                if (status is "declined" or "cancelled") { await Call(code, HttpMethod.Post, "/pc/approve", new { id, decision = "reject" }, stop); return; }
            }
        }
        catch (Exception) { /* approval expire ho jaye to Worker khud purana command nahi chalata */ }
        finally { SeenApprovals.Remove(id); }
    }

    static void Warn(Kernel k, string code)
    {
        if (_warnedFor == code) return;
        _warnedFor = code;
        k.Show(new Scene("notice", [new Notice("Yaar Wapzen code qabool nahi ho raha. Connections page par Wapzen wala code check karo, wohi hona chahiye jo Worker par PC_QUEUE_SECRET mein lagaya hai.", "warn")], null, 14));
    }

    static async Task<JsonElement?> Call(string code, HttpMethod method, string path, object? body, CancellationToken stop)
    {
        using var req = new HttpRequestMessage(method, Base + path);
        req.Headers.Add("x-pc-secret", code);
        if (body != null) req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var res = await Http.SendAsync(req, stop);
        if (!res.IsSuccessStatusCode) return null;
        var text = await res.Content.ReadAsStringAsync(stop);
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }
}
