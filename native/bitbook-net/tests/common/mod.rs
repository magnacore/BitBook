// SPDX-License-Identifier: GPL-3.0-or-later
//! Helpers shared by the integration tests.

use std::ops::Deref;
use std::path::{Path, PathBuf};

/// A test's scratch directory under `CARGO_TARGET_TMPDIR` (inside the repo, never `/tmp`).
///
/// It's emptied when created and deleted when dropped, so test data never piles up. If the test failed
/// (the thread is panicking), it's kept and its path printed, for diagnosis; the next run of that test
/// reuses and wipes it.
pub struct Scratch(PathBuf);

impl Scratch {
    /// Creates `<CARGO_TARGET_TMPDIR>/<name>`, removing anything a previous run left there.
    #[must_use]
    pub fn new(name: &str) -> Self {
        let dir = Path::new(env!("CARGO_TARGET_TMPDIR")).join(name);
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).expect("create the scratch directory");
        Self(dir)
    }
}

impl Deref for Scratch {
    type Target = Path;

    fn deref(&self) -> &Path {
        &self.0
    }
}

impl Drop for Scratch {
    fn drop(&mut self) {
        if std::thread::panicking() {
            eprintln!("test failed: keeping {} for diagnosis", self.0.display());
        } else {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }
}
