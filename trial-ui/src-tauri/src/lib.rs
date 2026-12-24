use tauri::{Emitter, LogicalPosition, LogicalSize, Manager};
use tauri_plugin_global_shortcut::{Code, GlobalShortcutExt, Modifiers, Shortcut, ShortcutState};

/// Band halat mein click-through: mouse seedha neeche wali app ko jata hai,
/// aisa lagta hai kuch khula hi nahi. Khulne par frontend band kar deta hai.
#[tauri::command]
fn set_click_through(window: tauri::WebviewWindow, on: bool) {
    let _ = window.set_ignore_cursor_events(on);
    if !on {
        let _ = window.set_focus();
    }
}

#[cfg_attr(mobile, tauri::mobile_entry_point)]
pub fn run() {
    tauri::Builder::default()
        .plugin(tauri_plugin_global_shortcut::Builder::new().build())
        .invoke_handler(tauri::generate_handler![set_click_through])
        .setup(|app| {
            let win = app.get_webview_window("main").expect("main window");
            // Screen ke oopar poori chaudai, sirf oopar wala hissa.
            if let Ok(Some(monitor)) = win.primary_monitor() {
                let scale = monitor.scale_factor();
                let size = monitor.size();
                let w = size.width as f64 / scale;
                let _ = win.set_position(LogicalPosition::new(0.0, 0.0));
                let _ = win.set_size(LogicalSize::new(w, 560.0));
            }
            let _ = win.set_always_on_top(true);
            let _ = win.set_ignore_cursor_events(true);
            let _ = win.show();

            // Hotkeys: Ctrl+Alt+V baat, Ctrl+Alt+Space type, Ctrl+Alt+End stop.
            let mods = Modifiers::CONTROL | Modifiers::ALT;
            let keys = [
                (Shortcut::new(Some(mods), Code::KeyV), "talk"),
                (Shortcut::new(Some(mods), Code::Space), "type"),
                (Shortcut::new(Some(mods), Code::End), "stop"),
            ];
            for (shortcut, name) in keys {
                let handle = app.handle().clone();
                let name = name.to_string();
                let _ = app.global_shortcut().on_shortcut(shortcut, move |_app, _sc, event| {
                    if event.state() == ShortcutState::Pressed {
                        if let Some(w) = handle.get_webview_window("main") {
                            let _ = w.set_ignore_cursor_events(false);
                            let _ = w.set_focus();
                            let _ = w.emit("overlay", name.clone());
                        }
                    }
                });
            }
            Ok(())
        })
        .run(tauri::generate_context!())
        .expect("PC Agent UI Trial chalane mein error");
}
