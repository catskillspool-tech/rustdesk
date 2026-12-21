use hbb_common::{config::{self, Config}, serde_json};
use winreg::{enums::HKEY_LOCAL_MACHINE, RegKey};

const MODE_KEY: &str = r"SOFTWARE\DesktopRemote\Management";

fn installed_location() -> String {
    RegKey::predef(HKEY_LOCAL_MACHINE)
        .open_subkey(r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Desktop")
        .and_then(|key| key.get_value("InstallLocation")).unwrap_or_default()
}

pub(crate) fn viewer_only() -> bool {
    let machine = RegKey::predef(HKEY_LOCAL_MACHINE);
    let mode = machine.open_subkey(MODE_KEY)
        .and_then(|key| key.get_value::<String, _>("Mode")).unwrap_or_default();
    mode == "viewer" || (mode.is_empty() && installed_location().is_empty())
}

pub(crate) fn initialize() {
    if viewer_only() {
        config::HARD_SETTINGS.write().unwrap().insert("conn-type".to_owned(), "outgoing".to_owned());
    }
}

pub(crate) fn fresh_install_commands() -> &'static str {
    if installed_location().is_empty() {
        r#"reg add "HKLM\SOFTWARE\DesktopRemote\Management" /v Mode /t REG_SZ /d viewer /f"#
    } else { "" }
}

pub(crate) fn local_status() -> String {
    use base::config::keys;
    serde_json::json!({
        "product":"DesktopRemote", "architecture":"x64", "management_protocol":2,
        "product_version":crate::desktop_update::current_product_version().unwrap_or_default(),
        "id":Config::get_id(), "id_source":"native", "viewer_only":config::is_outgoing_only(),
        "idle":crate::updater::has_no_active_conns(),
        "approval_mode":Config::get_option(keys::OPTION_APPROVE_MODE),
        "server_key_confirmed":Config::get_key_confirmed(),
        "server_identity":{
            "id_server":Config::get_option(keys::OPTION_CUSTOM_RENDEZVOUS_SERVER),
            "relay_server":Config::get_option(keys::OPTION_RELAY_SERVER),
            "key":Config::get_option(keys::OPTION_KEY)
        }
    }).to_string()
}

pub(crate) fn all_sessions_idle() -> bool {
    if !crate::updater::has_no_active_conns() { return false; }
    // The existing synchronous IPC client owns its runtime. Keep it off any
    // Flutter bridge runtime and query the actual host, not a new CLI process.
    std::thread::spawn(|| {
        crate::ipc::get_config("desktop-management-status").ok().flatten()
            .and_then(|value| serde_json::from_str::<serde_json::Value>(&value).ok())
            .and_then(|value| value.get("idle").and_then(|value| value.as_bool()))
            .unwrap_or(false)
    }).join().unwrap_or(false)
}

pub(crate) fn dispatch_cli(args: &[String]) -> bool {
    if args.len() != 1 { return false; }
    match args[0].as_str() {
        "--desktop-management-audit-config" => {
            match audit_config() {
                Ok(value) => println!("{value}"),
                Err(_) => println!("{{\"error\":\"config_audit_unavailable\"}}"),
            }
            true
        }
        "--desktop-management-require-local-approval" => {
            if viewer_only() && crate::platform::is_elevated(None).unwrap_or(false) {
                crate::ipc::set_option("approve-mode", "click");
                Config::set_option("approve-mode".to_owned(), "click".to_owned());
                println!("{{\"configured\":true}}");
            } else { println!("{{\"configured\":false}}"); }
            true
        }
        "--desktop-management-status" => {
            // Called only from the synchronous CLI entry, using the established
            // IPC client. Do not create a runtime inside the async IPC handler.
            let status = crate::ipc::get_config("desktop-management-status")
                .ok().flatten().unwrap_or_else(|| {
                    let mut status: serde_json::Value = serde_json::from_str(&local_status())
                        .unwrap_or_else(|_| serde_json::json!({}));
                    status["idle"] = serde_json::Value::Null;
                    status.to_string()
                });
            println!("{status}");
            true
        }
        "--desktop-management-update-check" => {
            println!("{}", crate::desktop_update::command("check"));
            true
        }
        _ => false,
    }
}

fn audit_config() -> hbb_common::ResultType<String> {
    use sha2::{Digest, Sha256};
    if !crate::platform::is_elevated(None).unwrap_or(false) { hbb_common::bail!("administrator required"); }
    let windows = std::env::var("SystemRoot")?;
    let mut profiles = vec![("current", Config::file().parent().ok_or_else(|| hbb_common::anyhow::anyhow!("missing config directory"))?.to_path_buf())];
    for (name, relative) in [
        ("system", r"System32\config\systemprofile\AppData\Roaming\Desktop\config"),
        ("system32", r"SysWOW64\config\systemprofile\AppData\Roaming\Desktop\config"),
        ("local-service", r"ServiceProfiles\LocalService\AppData\Roaming\Desktop\config"),
    ] { profiles.push((name, std::path::Path::new(&windows).join(relative))); }
    let mut result = std::collections::BTreeMap::new();
    for (profile, directory) in profiles {
        for file in ["Desktop.toml", "Desktop2.toml"] {
            let path = directory.join(file);
            if !path.exists() { continue; }
            let mut config: hbb_common::toml::Value = hbb_common::toml::from_str(&std::fs::read_to_string(path)?)?;
            if let Some(table) = config.as_table_mut() {
                for volatile in ["key_confirmed", "keys_confirmed", "rendezvous_server", "nat_type", "serial"] { table.remove(volatile); }
            }
            result.insert(format!("{profile}/{file}"), format!("{:x}", Sha256::digest(serde_json::to_vec(&config)?)));
        }
    }
    Ok(serde_json::to_string(&result)?)
}

pub(crate) fn after_local_uninstall_commands() -> String {
    let Some(helper) = component_path() else { return String::new(); };
    let helper = helper.to_string_lossy().replace('&', "^&");
    format!("\r\nif exist \"{helper}\" \"{helper}\" --after-local-uninstall\r\n")
}

fn component_path() -> Option<std::path::PathBuf> {
    let machine = RegKey::predef(HKEY_LOCAL_MACHINE);
    let program_files: String = machine.open_subkey(r"SOFTWARE\Microsoft\Windows\CurrentVersion")
        .and_then(|key| key.get_value("ProgramFilesDir")).ok()?;
    Some(std::path::Path::new(&program_files).join(r"DesktopRemoteManagement\DesktopManager.exe"))
}

pub(crate) fn component_installed() -> bool {
    component_path().is_some_and(|path| path.is_file())
}

pub(crate) fn machine_weekly_checks() -> Option<bool> {
    if !component_installed() { return None; }
    Some(RegKey::predef(HKEY_LOCAL_MACHINE).open_subkey(MODE_KEY)
        .and_then(|key| key.get_value::<u32, _>("WeeklyUpdates")).unwrap_or(0) == 1)
}

pub(crate) fn command(action: &str) -> String {
    if action == "summary" {
        let key = RegKey::predef(HKEY_LOCAL_MACHINE).open_subkey(MODE_KEY).ok();
        let text = |name: &str| key.as_ref().and_then(|key| key.get_value::<String, _>(name).ok()).unwrap_or_default();
        return serde_json::json!({"component_installed":component_installed(), "mode":text("Mode"),
            "weekly_checks":machine_weekly_checks(), "last_check":text("LastUpdateCheck"),
            "available_version":text("AvailableVersion"), "update_state":text("UpdateState")}).to_string();
    }
    let argument = match action { "open-pair" => "--pair", "open-updates" => "--updates", _ => return "{}".to_owned() };
    let Some(path) = component_path().filter(|path| path.is_file()) else {
        return serde_json::json!({"message":"Install the full Desktop managed review package first."}).to_string();
    };
    use std::os::windows::ffi::OsStrExt;
    let wide = |value: &std::ffi::OsStr| value.encode_wide().chain(Some(0)).collect::<Vec<_>>();
    let verb = wide(std::ffi::OsStr::new("runas"));
    let executable = wide(path.as_os_str());
    let arguments = wide(std::ffi::OsStr::new(argument));
    let result = unsafe { winapi::um::shellapi::ShellExecuteW(std::ptr::null_mut(), verb.as_ptr(), executable.as_ptr(), arguments.as_ptr(), std::ptr::null(), 1) };
    serde_json::json!({"message":if result as usize > 32 { "Windows opened the local management approval window." } else { "Windows declined or blocked the management window; no security setting was changed." }}).to_string()
}
