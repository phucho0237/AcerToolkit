//! The probe runs as administrator: its manifest asks for it (the Acer firmware answers administrators only).

fn main() {
    println!("cargo:rustc-link-arg-bin=acertoolkit-probe=/MANIFEST:EMBED");
    println!("cargo:rustc-link-arg-bin=acertoolkit-probe=/MANIFESTUAC:level='requireAdministrator'");
    println!("cargo:rerun-if-changed=build.rs");
}
