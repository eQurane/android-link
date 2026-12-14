fn main() {
    slint_build::compile_with_config(
        "ui/main.slint",
        slint_build::CompilerConfiguration::new().with_style("fluent".into()),
    )
    .unwrap();
    if std::env::var("CARGO_CFG_TARGET_ENV").as_deref() == Ok("gnu") {
        let out = std::path::PathBuf::from(std::env::var_os("OUT_DIR").unwrap()).join("app.o");
        assert!(
            std::process::Command::new("windres")
                .args(["app.rc", "-O", "coff", "-o"])
                .arg(&out)
                .status()
                .unwrap()
                .success()
        );
        println!(
            "cargo:rustc-link-arg-bin=android-link-slint={}",
            out.display()
        );
        println!("cargo:rerun-if-changed=app.rc");
        println!("cargo:rerun-if-changed=assets/AndroidLink.ico");
    }
}
