fn main() {
    #[cfg(windows)]
    {
        use std::io::Write;
        let mut res = winres::WindowsResource::new();
        println!("cargo:rerun-if-env-changed=DESKTOP_BRANDING");
        if std::env::var("DESKTOP_BRANDING").as_deref() == Ok("1") {
            println!("cargo:rustc-cfg=desktop_branding");
            res.set_icon("../../flutter/windows/runner/resources/desktop_icon.ico")
                .set("ProductName", "Desktop")
                .set("CompanyName", "Desktop")
                .set("OriginalFilename", "DesktopRemote-Setup-1.5.5.1.exe")
                .set("FileDescription", "Desktop Remote Access Setup")
                .set("ProductVersion", "1.5.5.1")
                .set_version_info(winres::VersionInfo::PRODUCTVERSION, 0x0001_0005_0005_0001);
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

