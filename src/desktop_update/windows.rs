use super::{verify_envelope, Release, Version, FEED, MAX_ENVELOPE};
use hbb_common::{anyhow::anyhow, bail, config::LocalConfig, log, ResultType};
use serde_derive::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::{
    fs,
    io::{Read, Write},
    path::Path,
    sync::{Mutex, Once},
    time::{Duration, SystemTime, UNIX_EPOCH},
};

const CHECK_OPTION: &str = "desktop-update-scheduled-checks";
const PENDING_OPTION: &str = "desktop-update-pending";
const PUBLIC_KEY: &[u8] = include_bytes!("../../res/desktop-update-public.pkcs1.der");
const SPKI: &[u8] = include_bytes!("../../res/desktop-update-public.spki.der");
const FINGERPRINT: &str = include_str!("../../res/desktop-update-public.sha256");

struct State {
    status: String,
    message: String,
    available: Option<Release>,
}
lazy_static::lazy_static! {
    static ref STATE: Mutex<State> = Mutex::new(State {
        status: "idle".to_owned(), message: "Check for Desktop updates.".to_owned(), available: None,
    });
}

#[derive(Deserialize, Serialize)]
struct Pending {
    version: String,
    process: u32,
}

pub(crate) fn start_optional_checks() {
    static START: Once = Once::new();
    START.call_once(|| {
        std::thread::spawn(|| {
            loop {
                std::thread::sleep(Duration::from_secs(60));
                if crate::desktop_management::component_installed() { continue; }
                let now = SystemTime::now().duration_since(UNIX_EPOCH).map(|value| value.as_secs()).unwrap_or(0);
                let last = LocalConfig::get_option("desktop-update-last-weekly-check").parse::<u64>().unwrap_or(0);
                if LocalConfig::get_option(CHECK_OPTION) == "Y"
                    && now.saturating_sub(last) >= 604800
                {
                    LocalConfig::set_option("desktop-update-last-weekly-check".to_owned(), now.to_string());
                    let _response = command("check");
                }
            }
        });
    });
}

pub(crate) fn command(action: &str) -> String {
    let Ok(mut state) = STATE.try_lock() else {
        return serde_json::json!({"status":"busy","message":"An update check or download is already running."}).to_string();
    };
    if let Err(error) = perform(action, &mut state) {
        state.status = "failed".to_owned();
        state.message = error.to_string();
    }
    serde_json::json!({"status":state.status,"message":state.message,
        "available_version":state.available.as_ref().map(|release| &release.version),
        "scheduled_checks":LocalConfig::get_option(CHECK_OPTION) == "Y",
        "managed_weekly_checks":crate::desktop_management::machine_weekly_checks()})
    .to_string()
}

fn perform(action: &str, state: &mut State) -> ResultType<()> {
    if !matches!(action, "state" | "check" | "install") {
        bail!("Unsupported Desktop update action");
    }
    if crate::get_app_name() != "Desktop" || !crate::platform::is_installed() {
        bail!("Install Desktop before using this update channel");
    }
    let registered = Path::new(&crate::platform::get_reg("InstallLocation")).join("Desktop.exe");
    if !registered.is_absolute()
        || registered.canonicalize()? != std::env::current_exe()?.canonicalize()?
    {
        bail!("Open the installed Desktop client to check for updates");
    }
    let installed = pe_product_version(&registered)?;
    let pending = LocalConfig::get_option(PENDING_OPTION);
    if !pending.is_empty() {
        let pending: Pending = serde_json::from_str(&pending)?;
        if pending.process != std::process::id() {
            if installed == Version::parse(&pending.version)? {
                state.status = "installed".to_owned();
                state.message = format!("Desktop {} is installed and verified.", pending.version);
            } else {
                state.status = "failed".to_owned();
                state.message = "The requested update was not installed. Windows may have declined it; the existing installation remains.".to_owned();
            }
            LocalConfig::set_option(PENDING_OPTION.to_owned(), String::new());
        }
    }
    if action == "state" {
        return Ok(());
    }
    if action == "install" && !crate::desktop_management::all_sessions_idle() {
        bail!("Close active remote sessions before updating Desktop");
    }
    if crate::platform::is_msi_installed()? {
        bail!("This EXE update channel cannot replace an MSI installation");
    }
    if format!("{:x}", Sha256::digest(SPKI)) != FINGERPRINT.trim() || PUBLIC_KEY.is_empty() {
        bail!("The pinned publisher key is not configured correctly");
    }
    let client = reqwest::blocking::Client::builder()
        .redirect(reqwest::redirect::Policy::none())
        .connect_timeout(Duration::from_secs(20))
        .timeout(Duration::from_secs(if action == "check" { 30 } else { 600 }))
        .build()?;
    let response = client.get(FEED).send()?;
    if response.status() == reqwest::StatusCode::NOT_FOUND {
        state.status = "no_release".to_owned();
        state.message = "No Desktop update has been published.".to_owned();
        state.available = None;
        return Ok(());
    }
    let response = response.error_for_status()?;
    if response.status().is_redirection() {
        bail!("Update feed redirects are refused");
    }
    let mut envelope = Vec::new();
    response.take(MAX_ENVELOPE + 1).read_to_end(&mut envelope)?;
    let release = verify_envelope(&envelope, installed, PUBLIC_KEY)?;
    let Some(release) = release else {
        state.status = "current".to_owned();
        state.message = "Desktop is up to date.".to_owned();
        state.available = None;
        return Ok(());
    };
    if action == "check" {
        state.message = format!(
            "Desktop {} is available. Installation requires your approval.",
            release.version
        );
        state.status = "available".to_owned();
        state.available = Some(release);
        return Ok(());
    }
    // Fetch and authenticate fresh metadata again on every Install action.
    // The UI never supplies an executable path, URL, digest or command line.
    if !state.available.as_ref().is_some_and(|approved| {
        approved.version == release.version
            && approved.sha256 == release.sha256
            && approved.bytes == release.bytes
    }) {
        bail!("The release changed. Check for updates again before installing.");
    }
    let path = std::env::temp_dir().join(format!(
        "desktop-remote-update-{}.exe",
        uuid::Uuid::new_v4()
    ));
    let mut file = fs::OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(&path)?;
    let result = (|| -> ResultType<()> {
        let response = client
            .get(&release.download_url)
            .send()?
            .error_for_status()?;
        if response.status().is_redirection() {
            bail!("Installer redirects are refused");
        }
        if response
            .content_length()
            .is_some_and(|size| size != release.bytes)
        {
            bail!("Installer Content-Length mismatch");
        }
        let mut source = response.take(release.bytes + 1);
        let mut hasher = Sha256::new();
        let mut size = 0u64;
        let mut buffer = [0u8; 64 * 1024];
        loop {
            let count = source.read(&mut buffer)?;
            if count == 0 {
                break;
            }
            size += count as u64;
            if size > release.bytes {
                bail!("Installer exceeds its signed size");
            }
            hasher.update(&buffer[..count]);
            file.write_all(&buffer[..count])?;
        }
        file.sync_all()?;
        drop(file);
        if size != release.bytes
            || !format!("{:x}", hasher.finalize()).eq_ignore_ascii_case(&release.sha256)
        {
            bail!("Installer size or SHA-256 mismatch");
        }
        let expected = Version::parse(&release.version)?;
        if pe_product_version(&path)? != expected {
            bail!("Installer PE ProductVersion does not match the signed release");
        }
        if !crate::desktop_management::all_sessions_idle() {
            bail!("A remote session started; update was deferred");
        }
        // Existing Windows handoff copies and rechecks the hash in its protected
        // elevation staging area and retains normal Windows approval/policies.
        LocalConfig::set_option(
            PENDING_OPTION.to_owned(),
            serde_json::to_string(&Pending {
                version: release.version.clone(),
                process: std::process::id(),
            })?,
        );
        let launched = crate::platform::update_to_verified(
            path.to_str()
                .ok_or_else(|| anyhow!("Invalid update path"))?,
            &release.sha256,
            release.bytes,
        );
        if launched.is_err() {
            LocalConfig::set_option(PENDING_OPTION.to_owned(), String::new());
        }
        launched
    })();
    if let Err(error) = fs::remove_file(&path) {
        if error.kind() != std::io::ErrorKind::NotFound {
            log::warn!("Could not remove Desktop update temporary file: {error}");
        }
    }
    result?;
    state.status = "installing".to_owned();
    state.message =
        "Installer launched. Completion will be verified after Desktop restarts.".to_owned();
    state.available = None;
    Ok(())
}

pub(super) fn pe_product_version(path: &Path) -> ResultType<Version> {
    use std::{ffi::c_void, os::windows::ffi::OsStrExt, ptr};
    use std::io::{Seek, SeekFrom};
    let mut executable = fs::File::open(path)?;
    let mut dos = [0u8; 64];
    executable.read_exact(&mut dos)?;
    if &dos[..2] != b"MZ" { bail!("Not a Windows executable"); }
    let offset = u32::from_le_bytes(dos[60..64].try_into()?);
    if offset < 64 || offset > 1024 * 1024 { bail!("Invalid PE header offset"); }
    executable.seek(SeekFrom::Start(offset as u64))?;
    let mut header = [0u8; 6];
    executable.read_exact(&mut header)?;
    if &header[..4] != b"PE\0\0" || u16::from_le_bytes([header[4], header[5]]) != 0x8664 {
        bail!("Desktop requires an x64 Windows executable");
    }
    #[link(name = "version")]
    extern "system" {
        fn GetFileVersionInfoSizeW(name: *const u16, handle: *mut u32) -> u32;
        fn GetFileVersionInfoW(
            name: *const u16,
            handle: u32,
            length: u32,
            data: *mut c_void,
        ) -> i32;
        fn VerQueryValueW(
            data: *const c_void,
            block: *const u16,
            output: *mut *mut c_void,
            length: *mut u32,
        ) -> i32;
    }
    let filename: Vec<u16> = path.as_os_str().encode_wide().chain(Some(0)).collect();
    let size = unsafe { GetFileVersionInfoSizeW(filename.as_ptr(), ptr::null_mut()) };
    if size == 0 || size > 1024 * 1024 {
        bail!("Missing or invalid PE version resource");
    }
    let mut buffer = vec![0u8; size as usize];
    let root = [b'\\' as u16, 0];
    let mut output = ptr::null_mut();
    let mut length = 0;
    let ok = unsafe {
        GetFileVersionInfoW(filename.as_ptr(), 0, size, buffer.as_mut_ptr().cast()) != 0
            && VerQueryValueW(
                buffer.as_ptr().cast(),
                root.as_ptr(),
                &mut output,
                &mut length,
            ) != 0
    };
    let start = buffer.as_ptr() as usize;
    let address = output as usize;
    if !ok
        || length < 52
        || address < start
        || address
            .checked_add(52)
            .map_or(true, |end| end > start + buffer.len())
    {
        bail!("Cannot read fixed PE ProductVersion");
    }
    let info = unsafe { ptr::read_unaligned(output.cast::<[u32; 13]>()) };
    if info[0] != 0xFEEF04BD {
        bail!("Invalid fixed PE version signature");
    }
    let translation: Vec<u16> = "\\VarFileInfo\\Translation".encode_utf16().chain(Some(0)).collect();
    let mut translation_ptr = ptr::null_mut();
    let mut translation_length = 0;
    let translated = unsafe { VerQueryValueW(buffer.as_ptr().cast(), translation.as_ptr(), &mut translation_ptr, &mut translation_length) } != 0;
    let address = translation_ptr as usize;
    if !translated || translation_length < 4 || address < start || address.checked_add(4).map_or(true, |end| end > start + buffer.len()) {
        bail!("Missing PE product translation");
    }
    let pair = unsafe { ptr::read_unaligned(translation_ptr.cast::<[u16; 2]>()) };
    let query: Vec<u16> = format!("\\StringFileInfo\\{:04x}{:04x}\\ProductName", pair[0], pair[1]).encode_utf16().chain(Some(0)).collect();
    let mut name_ptr = ptr::null_mut();
    let mut name_length = 0;
    let named = unsafe { VerQueryValueW(buffer.as_ptr().cast(), query.as_ptr(), &mut name_ptr, &mut name_length) } != 0;
    let address = name_ptr as usize;
    if !named || name_length == 0 || name_length > 256 || address < start || address.checked_add(name_length as usize * 2).map_or(true, |end| end > start + buffer.len()) {
        bail!("Missing PE ProductName");
    }
    let name = unsafe { std::slice::from_raw_parts(name_ptr.cast::<u16>(), name_length as usize) };
    if String::from_utf16(name)?.trim_end_matches('\0') != "Desktop" { bail!("Installer PE product is not Desktop"); }
    Ok(Version([
        (info[4] >> 16) as u16,
        info[4] as u16,
        (info[5] >> 16) as u16,
        info[5] as u16,
    ]))
}
