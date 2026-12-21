use base::config::keys;
use hbb_common::config;

pub(crate) fn initialize() {
    *config::APP_NAME.write().unwrap() = "Desktop".to_owned();
    crate::desktop_management::initialize();
    let mut defaults = config::DEFAULT_SETTINGS.write().unwrap();
    for (key, value) in [
        (keys::OPTION_CUSTOM_RENDEZVOUS_SERVER, "129.213.53.59"),
        (keys::OPTION_RELAY_SERVER, "129.213.53.59"),
        (keys::OPTION_API_SERVER, ""),
        (
            keys::OPTION_KEY,
            "JAtpWUQi2Pz74bPSRCzc+xulokjKeg9YHdqZtffqWls=",
        ),
        (keys::OPTION_ALLOW_AUTO_UPDATE, "N"),
    ] {
        defaults.insert(key.to_owned(), value.to_owned());
    }
    config::BUILTIN_SETTINGS
        .write()
        .unwrap()
        .insert("desktop-branding".to_owned(), "Y".to_owned());
}

pub(crate) fn install_options(options: &str) -> String {
    options
        .split_whitespace()
        .filter(|option| !matches!(*option, "startmenu" | "desktopicon"))
        .collect::<Vec<_>>()
        .join(" ")
}

// Use the normal visible Windows startup entry rather than a Start menu link.
// The caller validates and escapes the executable for the elevated CMD script.
pub(crate) fn tray_startup_commands(exe: &str) -> String {
    format!(
        r#"reg add "HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run" /v "Desktop Tray" /t REG_SZ /d "\"{exe}\" --tray" /f
if exist "%PROGRAMDATA%\Microsoft\Windows\Start Menu\Programs\Startup\Desktop Tray.lnk" del /f /q "%PROGRAMDATA%\Microsoft\Windows\Start Menu\Programs\Startup\Desktop Tray.lnk"
"#
    )
}

pub(crate) fn remove_tray_startup_commands() -> &'static str {
    r#"reg delete "HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run" /v "Desktop Tray" /f"#
}

#[cfg(test)]
mod tests {
    use super::install_options;

    #[test]
    fn installation_omits_shortcuts_and_preserves_other_choices() {
        assert_eq!(install_options("desktopicon startmenu printer"), "printer");
        assert_eq!(install_options("startmenu"), "");
        assert_eq!(install_options("desktopicon"), "");
        assert_eq!(install_options("printer"), "printer");
    }
}
