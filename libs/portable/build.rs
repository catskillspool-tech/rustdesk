fn main() {
    #[cfg(windows)]
    {
        use std::io::Write;
        let mut res = winres::WindowsResource::new();
        println!("cargo:rerun-if-env-changed=DESKTOP_BRANDING");
        println!("cargo:rerun-if-env-changed=DESKTOP_PACKAGE_VERSION");
        if std::env::var("DESKTOP_BRANDING").as_deref() == Ok("1") {
            let version = std::env::var("DESKTOP_PACKAGE_VERSION").unwrap_or_else(|_| "1.5.5.2".to_owned());
            let parts = version.split('.').map(str::parse::<u16>).collect::<Result<Vec<_>, _>>().unwrap_or_default();
            if parts.len() != 4 { eprintln!("Invalid Desktop package version"); std::process::exit(1); }
            let numeric = parts.iter().fold(0u64, |value, part| (value << 16) | *part as u64);
            println!("cargo:rustc-cfg=desktop_branding");
            res.set_icon("../../flutter/windows/runner/resources/desktop_icon.ico")
                .set("ProductName", "Desktop")
                .set("CompanyName", "Desktop")
                .set("OriginalFilename", &format!("DesktopPayload-Setup-{version}.exe"))
                .set("FileDescription", "Desktop Remote Access Setup")
                .set("ProductVersion", &version)
                .set("FileVersion", &version)
                .set_version_info(winres::VersionInfo::PRODUCTVERSION, numeric)
                .set_version_info(winres::VersionInfo::FILEVERSION, numeric);
        } else {
            res.set_icon("../../res/icon.ico");
        }
        res.set_language(winapi::um::winnt::MAKELANGID(
            winapi::um::winnt::LANG_ENGLISH,
            winapi::um::winnt::SUBLANG_ENGLISH_US,
        ))
        .set_manifest_file("../../res/manifest.xml");
        match res.compile() {
            Err(e) => {
                write!(std::io::stderr(), "{}", e).unwrap();
                std::process::exit(1);
            }
            Ok(_) => {}
        }
    }
}

