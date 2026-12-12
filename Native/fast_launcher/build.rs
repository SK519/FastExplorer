use std::env;
use std::fs;
use std::path::{Path, PathBuf};
use std::process::Command;

fn main() {
    println!("cargo:rerun-if-changed=../../Assets/icon.ico");
    println!("cargo:rerun-if-env-changed=FASTEXPLORER_VERSION");

    let out_dir = PathBuf::from(env::var("OUT_DIR").expect("OUT_DIR not set"));
    let manifest_dir = PathBuf::from(env::var("CARGO_MANIFEST_DIR").expect("CARGO_MANIFEST_DIR not set"));
    let icon_path = manifest_dir
        .join("..")
        .join("..")
        .join("Assets")
        .join("icon.ico")
        .canonicalize()
        .expect("Assets/icon.ico not found");
    let icon_str = icon_path
        .to_string_lossy()
        .trim_start_matches(r"\\?\")
        .replace('\\', "/");

    let raw_ver = env::var("FASTEXPLORER_VERSION").unwrap_or_else(|_| "2.3.2".to_string());
    let clean_ver = raw_ver.trim().trim_start_matches(['v', 'V']);
    let mut parts: [u16; 4] = [0, 0, 0, 0];
    for (idx, seg) in clean_ver.split('.').take(4).enumerate() {
        let num_str: String = seg.chars().take_while(|c| c.is_ascii_digit()).collect();
        if let Ok(v) = num_str.parse::<u16>() {
            parts[idx] = v;
        }
    }
    let ver_comma = format!("{},{},{},{}", parts[0], parts[1], parts[2], parts[3]);
    let ver_dot = format!("{}.{}.{}.{}", parts[0], parts[1], parts[2], parts[3]);

    let manifest_path = out_dir.join("launcher.manifest");
    let manifest_content = r#"<?xml version="1.0" encoding="utf-8" standalone="yes"?>
<assembly manifestVersion="1.0" xmlns="urn:schemas-microsoft-com:asm.v1">
  <assemblyIdentity version="1.0.0.0" name="FastExplorer.Launcher"/>
  <trustInfo xmlns="urn:schemas-microsoft-com:asm.v3">
    <security>
      <requestedPrivileges>
        <requestedExecutionLevel level="asInvoker" uiAccess="false"/>
      </requestedPrivileges>
    </security>
  </trustInfo>
  <compatibility xmlns="urn:schemas-microsoft-com:compatibility.v1">
    <application>
      <supportedOS Id="{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}"/>
    </application>
  </compatibility>
</assembly>
"#;
    fs::write(&manifest_path, manifest_content).expect("Failed to write launcher.manifest");
    let manifest_str = manifest_path.to_string_lossy().replace('\\', "/");

    let rc_path = out_dir.join("app.rc");
    let res_path = out_dir.join("app.res");
    let rc_content = format!(
        r#"#pragma code_page(65001)
1 ICON "{icon_str}"
1 24 "{manifest_str}"

1 VERSIONINFO
FILEVERSION {ver_comma}
PRODUCTVERSION {ver_comma}
FILEFLAGSMASK 0x3fL
FILEFLAGS 0x0L
FILEOS 0x40004L
FILETYPE 0x1L
FILESUBTYPE 0x0L
BEGIN
    BLOCK "StringFileInfo"
    BEGIN
        BLOCK "040904b0"
        BEGIN
            VALUE "CompanyName", "FastExplorer"
            VALUE "FileDescription", "FastExplorer"
            VALUE "FileVersion", "{ver_dot}"
            VALUE "InternalName", "FastExplorer.exe"
            VALUE "OriginalFilename", "FastExplorer.exe"
            VALUE "ProductName", "FastExplorer"
            VALUE "ProductVersion", "{ver_dot}"
        END
    END
    BLOCK "VarFileInfo"
    BEGIN
        VALUE "Translation", 0x409, 1200
    END
END
"#
    );
    fs::write(&rc_path, rc_content).expect("Failed to write app.rc");

    let target_arch = env::var("CARGO_CFG_TARGET_ARCH").unwrap_or_else(|_| "x86_64".to_string());
    let kit_arch = if target_arch == "aarch64" { "arm64" } else { "x64" };
    let rc_exe = find_rc_exe(kit_arch).expect("rc.exe not found in PATH or Windows Kits 10");

    let status = Command::new(&rc_exe)
        .args([
            "/nologo",
            "/fo",
            res_path.to_str().expect("invalid res path"),
            rc_path.to_str().expect("invalid rc path"),
        ])
        .status()
        .expect("Failed to execute rc.exe");

    if !status.success() {
        panic!("rc.exe failed with exit code: {:?}", status.code());
    }

    println!("cargo:rustc-link-arg-bins={}", res_path.display());
}

fn find_rc_exe(kit_arch: &str) -> Option<PathBuf> {
    if let Ok(path_var) = env::var("PATH") {
        for dir in env::split_paths(&path_var) {
            let candidate = dir.join("rc.exe");
            if candidate.is_file() {
                return Some(candidate);
            }
        }
    }

    let kits_bin = Path::new(r"C:\Program Files (x86)\Windows Kits\10\bin");
    if kits_bin.is_dir() {
        if let Ok(entries) = fs::read_dir(kits_bin) {
            let mut versions: Vec<PathBuf> = entries
                .filter_map(|e| e.ok().map(|entry| entry.path()))
                .filter(|p| p.is_dir())
                .collect();
            versions.sort();
            versions.reverse();

            for ver_dir in &versions {
                let candidate = ver_dir.join(kit_arch).join("rc.exe");
                if candidate.is_file() {
                    return Some(candidate);
                }
            }
            if kit_arch != "x64" {
                for ver_dir in &versions {
                    let candidate = ver_dir.join("x64").join("rc.exe");
                    if candidate.is_file() {
                        return Some(candidate);
                    }
                }
            }
        }
    }

    None
}
