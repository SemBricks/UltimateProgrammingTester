// Embeds the exact compiler version into the binary so results can report it.
use std::process::Command;

fn main() {
    let rustc = std::env::var("RUSTC").unwrap_or_else(|_| "rustc".to_string());
    let version = Command::new(rustc)
        .arg("--version")
        .output()
        .ok()
        .and_then(|o| String::from_utf8(o.stdout).ok())
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty())
        .unwrap_or_else(|| "rustc (unknown version)".to_string());
    println!("cargo:rustc-env=PUT_RUSTC_VERSION={}", version);
    // Declares the cfg used by the "Track allocations = off" setting (older cargo just ignores this line).
    println!("cargo:rustc-check-cfg=cfg(upt_no_alloc_tracking)");
    println!("cargo:rerun-if-changed=build.rs");
}
