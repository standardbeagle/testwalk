//! The pause points work: `cargo test --manifest-path models/seams/Cargo.toml --features on --test parks`.
#![cfg(feature = "on")]

use statewalk_seams::{arm, reset, seam, settle, Outcome, SeamDirectory};
use std::io::{BufRead, BufReader, Read};
use std::process::{Command, Stdio};
use std::sync::Mutex;
use std::thread;
use std::time::Duration;

const LONG: Duration = Duration::from_secs(20);

// The points armed in this process are one table for all its threads, so its tests take turns.
static TURN: Mutex<()> = Mutex::new(());

#[test]
fn an_armed_point_parks_and_an_unarmed_one_does_not() {
    let _turn = TURN.lock().unwrap_or_else(|e| e.into_inner());
    arm("test.first", 1);
    let step = thread::spawn(|| {
        seam!("test.other");
        seam!("test.first");
        seam!("test.first");
    });
    let Outcome::Parked(parked) = settle(&step, LONG) else { panic!("it did not park") };
    assert_eq!("test.first", parked.point);
    assert!(matches!(settle(&step, Duration::from_millis(50)), Outcome::Blocked));
    parked.release();
    assert!(matches!(settle(&step, LONG), Outcome::Ended));
    reset();
}

#[test]
fn reset_releases_what_is_parked_and_disarms() {
    let _turn = TURN.lock().unwrap_or_else(|e| e.into_inner());
    arm("test.reset", -1);
    let step = thread::spawn(|| seam!("test.reset"));
    assert!(matches!(settle(&step, LONG), Outcome::Parked(_)));
    reset();
    assert!(matches!(settle(&step, LONG), Outcome::Ended));
    assert!(matches!(settle(&thread::spawn(|| seam!("test.reset")), LONG), Outcome::Ended));
}

/// Not a test of its own: the step that the next test runs in another process, this same program.
#[test]
#[ignore = "the other process of a_step_in_another_process_parks_through_a_folder"]
fn other_process() {
    eprintln!("read");
    seam!("test.between");
    eprintln!("written");
}

#[test]
fn a_step_in_another_process_parks_through_a_folder() {
    let place = std::env::temp_dir().join(format!("seams-{}", std::process::id()));
    let folder = SeamDirectory::new(&place).unwrap();
    folder.arm("a1", "test.between").unwrap();
    let mut step = Command::new(std::env::current_exe().unwrap())
        .args(["--ignored", "--exact", "other_process", "--nocapture"])
        .envs(folder.environment_for("a1"))
        .stdout(Stdio::null())
        .stderr(Stdio::piped())
        .spawn()
        .unwrap();
    let mut said = BufReader::new(step.stderr.take().unwrap());

    let parked = folder.settle("a1", &mut step, LONG).unwrap();
    assert!(matches!(&parked, Outcome::Parked(point) if point == "test.between"), "{parked:?}");
    let mut line = String::new();
    said.read_line(&mut line).unwrap();
    assert_eq!("read\n", line);
    assert!(folder.go("a1").unwrap());
    assert!(matches!(folder.settle("a1", &mut step, LONG).unwrap(), Outcome::Ended));
    let mut rest = String::new();
    said.read_to_string(&mut rest).unwrap();
    assert!(rest.starts_with("written"), "{rest}");
    std::fs::remove_dir_all(place).unwrap();
}
