//! Hands the tool the tag of the Vortex repository it is built against, read from `Cargo.lock`, so
//! the vectors record the release that wrote them with no copy of the pin to keep in step.
//! `vortex-row` is not published, so its own version says nothing: the tag is in its source.

use std::fs;

fn main() {
    println!("cargo:rerun-if-changed=Cargo.lock");
    let lock = fs::read_to_string("Cargo.lock").expect("Cargo.lock beside Cargo.toml");
    let tag = lock
        .split("[[package]]")
        .find_map(|package| {
            let mut fields = package.lines().map(str::trim);
            if fields.clone().find_map(|line| line.strip_prefix("name = "))? != "\"vortex-row\"" {
                return None;
            }
            let source = fields.find_map(|line| line.strip_prefix("source = "))?;
            let (_, tag) = source.split_once("?tag=")?;
            tag.split_once('#').map(|(tag, _)| tag.to_owned())
        })
        .expect("a vortex-row package taken at a tag in Cargo.lock");
    println!("cargo:rustc-env=VORTEX_ROW_TAG={tag}");
}
