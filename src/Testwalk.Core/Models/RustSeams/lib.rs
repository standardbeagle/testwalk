//! Pause points that let a statewalk race model drive this project's real code through one exact interleaving.
//! `testwalk init models rust --seams` wrote this crate; it is yours to change. In the product's Cargo.toml:
//!
//! ```toml
//! [dependencies]
//! statewalk_seams = { path = "models/seams" }
//!
//! [features]
//! statewalk = ["statewalk_seams/on"]
//! ```
//!
//! A pause point sits between two steps that something else can come between (a lock released, a row read, a file closed):
//!
//! ```ignore
//! statewalk_seams::seam!("orders.approve.read");
//! ```
//!
//! Without the feature the macro expands to nothing: a normal program holds no call, no point name and no code of this
//! crate. absence.rs checks that on the built programs, and looks for each point's name in their bytes, so give it a
//! dotted name that appears nowhere else.
//!
//! In a build with `--features statewalk`, a driver in the same process arms a point, starts a step in a thread and waits
//! until it parks there, ends or is blocked:
//!
//! ```ignore
//! arm("orders.approve.read", 1);
//! let step = std::thread::spawn(|| orders::approve(7));
//! if let Outcome::Parked(parked) = settle(&step, SETTLE) { parked.release(); }
//! ```
//!
//! For a step in another process the driver uses a [`SeamDirectory`]: it starts the process with `environment_for`, and
//! arms, settles and lets go through files in one folder. The files and variables are those of .NET's Statewalk.Seams, so
//! either side can be in another language. A point holds its whole thread, a thread of an async runtime too: give a driven
//! async program a worker thread per actor.

/// A pause point: nothing without the feature `on`.
#[cfg(not(feature = "on"))]
#[macro_export]
macro_rules! seam {
    ($point:literal) => {};
}

/// A pause point: holds the calling thread when a driver armed it, until the driver lets it go.
#[cfg(feature = "on")]
#[macro_export]
macro_rules! seam {
    ($point:literal) => {
        $crate::at($point)
    };
}

#[cfg(feature = "on")]
pub use on::*;

#[cfg(feature = "on")]
mod on {
    use std::collections::{HashMap, HashSet, VecDeque};
    use std::fs;
    use std::io;
    use std::path::{Path, PathBuf};
    use std::process::Child;
    use std::sync::{Condvar, LazyLock, Mutex, MutexGuard, PoisonError};
    use std::thread::{self, JoinHandle};
    use std::time::{Duration, Instant};

    pub const DIRECTORY_VARIABLE: &str = "STATEWALK_SEAMS_DIR";
    pub const ACTOR_VARIABLE: &str = "STATEWALK_SEAMS_ACTOR";
    /// How long a point waits for a driver in another process, so that a dead driver never wedges a product.
    pub const MAX_PAUSE: Duration = Duration::from_secs(120);
    /// How long a point waits for a driver in its own process. Then it panics in the step, so that a failed driver ends.
    pub const MAX_HELD: Duration = Duration::from_secs(20);
    /// How long without a park or an end until a step counts as blocked.
    pub const SETTLE: Duration = Duration::from_millis(400);
    const POLL: Duration = Duration::from_millis(5);

    // --- the product's side ---

    /// What `seam!` calls. Never inlined, so that a build with the points holds each name as it is written.
    #[inline(never)]
    pub fn at(point: &'static str) {
        let mut state = lock();
        if let Some(left) = state.armed.get_mut(point).filter(|left| **left != 0) {
            if *left > 0 {
                *left -= 1;
            }
            state.last += 1;
            let id = state.last;
            state.held.insert(id);
            state.pending.push_back(Parked { point: point.to_string(), id });
            CHANGED.notify_all();
            let (mut state, _) = CHANGED.wait_timeout_while(state, MAX_HELD, |s| s.held.contains(&id)).unwrap_or_else(PoisonError::into_inner);
            if state.held.remove(&id) {
                drop(state);
                panic!("statewalk seams: parked at {point} and never let go within {MAX_HELD:?}");
            }
            return;
        }
        drop(state);
        if let (Some(directory), Ok(actor)) = (std::env::var_os(DIRECTORY_VARIABLE), std::env::var(ACTOR_VARIABLE)) {
            if !directory.is_empty() && !actor.is_empty() {
                reach(Path::new(&directory), &actor, point);
            }
        }
    }

    fn reach(directory: &Path, actor: &str, point: &str) {
        let pid = std::process::id();
        let hit = directory.join(format!("{actor}.{point}.{pid}.hit"));
        let go = directory.join(format!("{actor}.{point}.{pid}.go"));
        // A rename, so exactly one process takes the arm.
        if fs::rename(directory.join(format!("{actor}.{point}.arm")), &hit).is_err() {
            return;
        }
        let limit = Instant::now() + MAX_PAUSE;
        while !go.exists() && Instant::now() < limit {
            thread::sleep(POLL);
        }
        // The hit first: while it is there, its go beside it says that it was let go.
        let _ = fs::remove_file(hit);
        let _ = fs::remove_file(go);
    }

    // --- the driver's side, in the same process ---

    #[derive(Default)]
    struct State {
        armed: HashMap<String, i64>, // point -> arrivals still to park; negative: every arrival
        held: HashSet<u64>,          // parked and not released
        pending: VecDeque<Parked>,   // parked and not yet returned by settle, oldest first
        last: u64,
    }

    static STATE: LazyLock<Mutex<State>> = LazyLock::new(Mutex::default);
    static CHANGED: Condvar = Condvar::new();

    fn lock() -> MutexGuard<'static, State> {
        STATE.lock().unwrap_or_else(PoisonError::into_inner)
    }

    /// One arrival at an armed point, held until `release` or `reset`.
    #[derive(Debug)]
    pub struct Parked {
        pub point: String,
        id: u64,
    }

    impl Parked {
        /// Lets the thread go on. Dropping a `Parked` does not.
        pub fn release(self) {
            lock().held.remove(&self.id);
            CHANGED.notify_all();
        }
    }

    /// How a step settled: it parked at an armed point, it ended, or neither happened within the window, so it waits for
    /// something (a lock that a parked step holds, for example).
    #[derive(Debug)]
    pub enum Outcome<P> {
        Parked(P),
        Ended,
        Blocked,
    }

    /// Parks the next `n` arrivals at `point`; a negative `n` parks every arrival, and 0 none.
    pub fn arm(point: &str, n: i64) {
        lock().armed.insert(point.to_string(), n);
    }

    /// Disarms every point and releases all that is parked: what a driver's reset calls between two scenarios. The
    /// released steps run on; join each before the next `arm`, or one of them parks in the new scenario.
    pub fn reset() {
        let mut state = lock();
        state.armed.clear();
        state.pending.clear();
        state.held.clear();
        CHANGED.notify_all();
    }

    /// Waits until `step` parks or ends, or until `window` is over. An arrival belongs to the step that was started or
    /// released last, so let one step go at a time. Once a blocked step goes on, two run: arm a different point for each.
    pub fn settle<T>(step: &JoinHandle<T>, window: Duration) -> Outcome<Parked> {
        let limit = Instant::now() + window;
        let mut state = lock();
        loop {
            let (ended, late) = (step.is_finished(), Instant::now() >= limit);
            if let Some(parked) = state.pending.pop_front() {
                return Outcome::Parked(parked);
            }
            if ended {
                return Outcome::Ended;
            }
            if late {
                return Outcome::Blocked;
            }
            state = CHANGED.wait_timeout(state, POLL).unwrap_or_else(PoisonError::into_inner).0;
        }
    }

    // --- the driver's side, for steps in other processes ---

    /// Pause points across processes, through files in one folder that the driver owns: `<actor>.<point>.arm`: armed;
    /// `<actor>.<point>.<pid>.hit`: parked there; `<actor>.<point>.<pid>.go`: let go. An actor's name holds no dot.
    pub struct SeamDirectory {
        path: PathBuf,
    }

    impl SeamDirectory {
        pub fn new(path: impl AsRef<Path>) -> io::Result<Self> {
            fs::create_dir_all(&path)?;
            Ok(Self { path: fs::canonicalize(path)? })
        }

        /// The variables to start `actor`'s process with: `Command::envs` takes them.
        pub fn environment_for(&self, actor: &str) -> [(&'static str, String); 2] {
            check(actor);
            [(DIRECTORY_VARIABLE, self.path.to_str().expect("the folder's path is UTF-8").to_string()), (ACTOR_VARIABLE, actor.to_string())]
        }

        /// `actor`'s process stops at `point`, the next time it reaches it.
        pub fn arm(&self, actor: &str, point: &str) -> io::Result<()> {
            check(actor);
            fs::write(self.path.join(format!("{actor}.{point}.arm")), "")
        }

        /// The point where `actor` is parked.
        pub fn parked_at(&self, actor: &str) -> io::Result<Option<String>> {
            Ok(self.hit(actor)?.map(|(_, point)| point))
        }

        /// Waits until `actor` parks or `process` exits, or until `window` is over.
        pub fn settle(&self, actor: &str, process: &mut Child, window: Duration) -> io::Result<Outcome<String>> {
            let limit = Instant::now() + window;
            loop {
                let late = Instant::now() >= limit;
                if process.try_wait()?.is_some() {
                    return Ok(Outcome::Ended);
                }
                if let Some(point) = self.parked_at(actor)? {
                    return Ok(Outcome::Parked(point));
                }
                if late {
                    return Ok(Outcome::Blocked);
                }
                thread::sleep(POLL);
            }
        }

        /// Lets a parked `actor` go on. False when it was not parked.
        pub fn go(&self, actor: &str) -> io::Result<bool> {
            let Some((hit, _)) = self.hit(actor)? else { return Ok(false) };
            fs::write(hit.with_extension("go"), "")?;
            Ok(true)
        }

        /// Disarms every point and lets every parked process go.
        pub fn reset(&self) -> io::Result<()> {
            for file in self.files()? {
                match file.extension().and_then(|e| e.to_str()) {
                    // Its process may have taken it since the folder was read.
                    Some("arm") => match fs::remove_file(&file) {
                        Err(e) if e.kind() != io::ErrorKind::NotFound => return Err(e),
                        _ => {}
                    },
                    Some("hit") => fs::write(file.with_extension("go"), "")?,
                    _ => {}
                }
            }
            Ok(())
        }

        fn files(&self) -> io::Result<Vec<PathBuf>> {
            fs::read_dir(&self.path)?.map(|entry| Ok(entry?.path())).collect()
        }

        fn hit(&self, actor: &str) -> io::Result<Option<(PathBuf, String)>> {
            check(actor);
            for file in self.files()? {
                let Some(name) = file.file_name().and_then(|n| n.to_str()) else { continue };
                let Some(rest) = name.strip_prefix(actor).and_then(|r| r.strip_prefix('.')).and_then(|r| r.strip_suffix(".hit")) else { continue };
                let Some((point, _pid)) = rest.rsplit_once('.') else { continue };
                // Looked at again after its go: a process that was let go removes the hit first, then the go.
                if !file.with_extension("go").exists() && file.exists() {
                    return Ok(Some((file.clone(), point.to_string())));
                }
            }
            Ok(None)
        }
    }

    fn check(actor: &str) {
        assert!(!actor.is_empty() && actor.chars().all(|c| c.is_ascii_alphanumeric() || c == '_' || c == '-'),
            "an actor's name is letters, digits, '_' and '-': {actor:?}");
    }
}
