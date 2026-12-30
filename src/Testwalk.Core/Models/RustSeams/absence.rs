//! A normal build of this project holds no pause point: `cargo test --manifest-path models/seams/Cargo.toml --test absence`.
//! It builds the project's programs, without the feature `statewalk` and with it, in a target folder of its own.
#![cfg(not(feature = "on"))]

use std::collections::BTreeSet;
use std::fs;
use std::path::{Path, PathBuf};
use std::process::Command;

/// The ways this project's programs are built. Put your release's own flags here: the check proves what it builds, for
/// this system, and nothing else.
const BUILDS: &[&[&str]] = &[&[], &["--release"]];

/// The feature of your programs' Cargo.toml that turns the points on.
const FEATURE: &str = "statewalk";

/// A text that is in every program with a pause point in it, and in no other.
const MACHINERY: &str = "STATEWALK_SEAMS_DIR";

#[test]
fn no_pause_point_is_in_a_normal_build() {
    let root = Path::new(env!("CARGO_MANIFEST_DIR")).join("../..").canonicalize().unwrap();
    let mut points = BTreeSet::new();
    points_in(&root, &root, &mut points);
    let traces: Vec<&str> = points.iter().map(String::as_str).chain([MACHINERY]).collect();
    let mut wrong = vec![];
    for flags in BUILDS {
        for program in build(&root, flags) {
            let bytes = fs::read(&program).unwrap();
            for trace in traces.iter().filter(|t| holds(&bytes, t)) {
                wrong.push(format!("{} built with {flags:?} holds {trace:?}", program.display()));
            }
        }
        if points.is_empty() {
            continue; // nothing that a driven program could hold
        }
        // The same search where every point has to be, so that it cannot pass by looking for the wrong thing.
        let driven: Vec<Vec<u8>> = build(&root, &[*flags, &["--features", FEATURE]].concat()).iter().map(|p| fs::read(p).unwrap()).collect();
        for trace in traces.iter().filter(|t| !driven.iter().any(|bytes| holds(bytes, t))) {
            wrong.push(format!("{trace:?} is in no program built with {flags:?} and the feature {FEATURE}, so its absence proves nothing; a program has to use the code it is in"));
        }
    }
    assert!(wrong.is_empty(), "{}", wrong.join("\n"));
}

/// The programs a build makes.
fn build(root: &Path, flags: &[&str]) -> Vec<PathBuf> {
    let out = Command::new(env!("CARGO"))
        .current_dir(root)
        .args(["build", "--bins", "--message-format=json-render-diagnostics", "--target-dir"])
        .arg(Path::new(env!("CARGO_TARGET_TMPDIR")).join("absence"))
        .args(flags)
        .output()
        .unwrap();
    assert!(out.status.success(), "cargo build {flags:?}:\n{}", String::from_utf8_lossy(&out.stderr));
    let said = String::from_utf8(out.stdout).unwrap();
    said.lines()
        .filter_map(|line| line.split_once("\"executable\":\"")?.1.split_once('"'))
        .map(|(path, _)| PathBuf::from(path.replace("\\\\", "\\")))
        .collect()
}

/// The name in each `seam!("...")` of the project's sources; a name that is no literal does not compile.
fn points_in(root: &Path, folder: &Path, points: &mut BTreeSet<String>) {
    for entry in fs::read_dir(folder).unwrap() {
        let path = entry.unwrap().path();
        let name = path.file_name().unwrap().to_string_lossy().into_owned();
        if path.is_dir() {
            if !name.starts_with('.') && name != "target" && name != "node_modules" && path != root.join("models/seams") && path != root.join("models/driver") {
                points_in(root, &path, points);
            }
        } else if name.ends_with(".rs") {
            let source = fs::read_to_string(&path).unwrap();
            let code: String = source.lines().filter(|l| !l.trim_start().starts_with("//")).collect::<Vec<_>>().join("\n");
            for call in code.split("seam!").skip(1) {
                let argument = call.trim_start_matches(|c: char| c.is_whitespace() || c == '(' || c == '{' || c == '[');
                if let Some((point, _)) = argument.strip_prefix('"').and_then(|a| a.split_once('"')) {
                    points.insert(point.to_string());
                }
            }
        }
    }
}

fn holds(bytes: &[u8], trace: &str) -> bool {
    bytes.windows(trace.len()).any(|w| w == trace.as_bytes())
}
