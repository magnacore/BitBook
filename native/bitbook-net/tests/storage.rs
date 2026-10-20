// SPDX-License-Identifier: GPL-3.0-or-later
//! TODO V7: can iroh-blobs 0.103 keep media in the BitBook folder without a second copy?
//!
//! Measures the store's *logical* behaviour (does it hold its own copy of the data?), which doesn't
//! depend on the filesystem. Physical disk use additionally depends on reflink support: btrfs, XFS
//! and APFS make copies nearly free, and ext4 and NTFS don't.

use std::fs;
use std::io::Write;
use std::path::{Path, PathBuf};

use iroh_blobs::api::blobs::{AddPathOptions, ExportMode, ExportOptions, ImportMode};
use iroh_blobs::store::fs::FsStore;
use iroh_blobs::{BlobFormat, Hash};

type TestResult = Result<(), Box<dyn std::error::Error + Send + Sync>>;

const MIB: usize = 1024 * 1024;

/// A fresh directory under Cargo's per-target temporary folder, inside the repository.
fn scratch(name: &str) -> PathBuf {
    let dir = Path::new(env!("CARGO_TARGET_TMPDIR")).join("storage").join(name);
    let _ = fs::remove_dir_all(&dir);
    fs::create_dir_all(&dir).expect("create scratch dir");
    dir
}

/// Deterministic pseudo-random bytes (xorshift64), so blobs don't compress or deduplicate.
fn write_random_file(path: &Path, len: usize, seed: u64) {
    let mut state = seed | 1;
    let mut data = Vec::with_capacity(len);
    while data.len() < len {
        state ^= state << 13;
        state ^= state >> 7;
        state ^= state << 17;
        data.extend_from_slice(&state.to_le_bytes());
    }
    data.truncate(len);
    fs::File::create(path)
        .and_then(|mut f| f.write_all(&data))
        .expect("write test file");
}

/// Size of an empty, synced store: the fixed database overhead, not per-blob data.
async fn empty_store_size(dir: &Path) -> u64 {
    let path = dir.join("store-empty");
    let store = FsStore::load(&path).await.expect("load empty store");
    store.sync_db().await.expect("sync");
    store.shutdown().await.expect("shutdown");
    dir_size(&path)
}

/// Total apparent size of all files below `dir`.
fn dir_size(dir: &Path) -> u64 {
    let mut total = 0;
    for entry in fs::read_dir(dir).expect("read dir").flatten() {
        let meta = entry.metadata().expect("metadata");
        total += if meta.is_dir() {
            dir_size(&entry.path())
        } else {
            meta.len()
        };
    }
    total
}

async fn import(
    store: &FsStore,
    path: &Path,
    mode: ImportMode,
) -> Result<Hash, Box<dyn std::error::Error + Send + Sync>> {
    let options = AddPathOptions {
        path: path.to_path_buf(),
        format: BlobFormat::Raw,
        mode,
    };
    Ok(store.add_path_with_opts(options).await?.hash)
}

#[tokio::test]
async fn reference_import_keeps_no_copy_of_the_data() -> TestResult {
    let dir = scratch("reference");
    let media = dir.join("video.bin");
    write_random_file(&media, 8 * MIB, 1);

    let referenced = FsStore::load(dir.join("store-ref")).await?;
    import(&referenced, &media, ImportMode::TryReference).await?;
    referenced.sync_db().await?;

    let copied = FsStore::load(dir.join("store-copy")).await?;
    import(&copied, &media, ImportMode::Copy).await?;
    copied.sync_db().await?;

    let baseline = empty_store_size(&dir).await;
    let referenced_size = dir_size(&dir.join("store-ref"));
    let copied_size = dir_size(&dir.join("store-copy"));
    println!(
        "V7 store sizes for an 8 MiB file: empty = {baseline} B, TryReference = {referenced_size} B, Copy = {copied_size} B"
    );

    // TryReference adds only metadata and the BLAKE3 outboard: well under 1% of the data.
    let referenced_overhead = referenced_size.saturating_sub(baseline);
    assert!(
        referenced_overhead < (8 * MIB / 100) as u64,
        "TryReference must not copy the data"
    );
    // Control: Copy really stores the data.
    assert!(
        copied_size.saturating_sub(baseline) >= (8 * MIB) as u64,
        "control: Copy must hold a full copy"
    );
    referenced.shutdown().await?;
    copied.shutdown().await?;
    Ok(())
}

#[tokio::test]
async fn move_export_places_a_download_without_a_second_copy() -> TestResult {
    let dir = scratch("export");
    let source = dir.join("source.bin");
    write_random_file(&source, 8 * MIB, 2);

    // A "downloaded" blob owned by the store.
    let store = FsStore::load(dir.join("store")).await?;
    let hash = import(&store, &source, ImportMode::Copy).await?;
    store.sync_db().await?;
    let before = dir_size(&dir.join("store"));

    let baseline = empty_store_size(&dir).await;
    let target = dir.join("folder-media.bin");
    let options = ExportOptions {
        hash,
        mode: ExportMode::TryReference,
        target: target.clone(),
    };
    store.export_with_opts(options).await?;
    store.sync_db().await?;
    let after = dir_size(&dir.join("store"));
    println!(
        "V7 store size around a move-export: empty = {baseline} B, before = {before} B, after = {after} B"
    );

    assert_eq!(
        fs::read(&target)?,
        fs::read(&source)?,
        "exported file must be byte-identical"
    );
    assert!(
        after.saturating_sub(baseline) < (8 * MIB / 100) as u64,
        "the data must have moved into the folder, not been copied"
    );
    assert!(
        before.saturating_sub(baseline) >= (8 * MIB) as u64,
        "control: before the export the store held the data"
    );
    // The store can still serve the blob from the new location.
    assert_eq!(store.get_bytes(hash).await?.len(), 8 * MIB);
    store.shutdown().await?;
    Ok(())
}

#[tokio::test]
async fn small_files_are_inlined_even_with_reference_mode() -> TestResult {
    let dir = scratch("inline");
    let small = dir.join("thumb.webp");
    write_random_file(&small, 8 * 1024, 3);

    let store = FsStore::load(dir.join("store")).await?;
    let hash = import(&store, &small, ImportMode::TryReference).await?;
    // Inlined into the store's database: deleting the original file doesn't lose the blob.
    fs::remove_file(&small)?;
    assert_eq!(store.get_bytes(hash).await?.len(), 8 * 1024);
    store.shutdown().await?;
    Ok(())
}

/// Safety: what happens when a user edits a referenced file after it was imported?
#[tokio::test]
async fn modifying_a_referenced_file_is_detected_not_served_silently() -> TestResult {
    let dir = scratch("tamper");
    let media = dir.join("photo.bin");
    write_random_file(&media, 4 * MIB, 4);

    let store = FsStore::load(dir.join("store")).await?;
    let hash = import(&store, &media, ImportMode::TryReference).await?;
    store.sync_db().await?;

    // Flip one byte in the middle of the referenced file.
    let mut bytes = fs::read(&media)?;
    bytes[2 * MIB] ^= 0xFF;
    fs::write(&media, &bytes)?;

    let read = store.get_bytes(hash).await;
    let served_correct_data = matches!(&read, Ok(data) if Hash::new(data) == hash);
    println!(
        "V7 tamper: get_bytes after modification -> {}",
        match &read {
            Ok(data) if Hash::new(data) == hash => "correct data (impossible after a flip)".to_string(),
            Ok(_) => "WRONG DATA returned without an error".to_string(),
            Err(e) => format!("error: {e}"),
        }
    );
    assert!(
        !served_correct_data,
        "the flipped byte can't produce the original hash"
    );
    store.shutdown().await?;
    Ok(())
}

/// Never risk data: when a referenced blob is dropped (its tag removed) and garbage collection runs, the
/// store deletes only its own files, never the user's file in the folder (`sidecar.proto`, WRITES).
#[tokio::test]
async fn garbage_collection_never_deletes_referenced_folder_files() -> TestResult {
    use iroh_blobs::HashAndFormat;
    use iroh_blobs::store::GcConfig;
    use iroh_blobs::store::fs::options::Options;

    let dir = scratch("gc");
    let media = dir.join("photo.bin");
    write_random_file(&media, MIB, 5);
    let original = fs::read(&media)?;
    let copied_source = dir.join("copied.bin");
    write_random_file(&copied_source, MIB, 6);

    let mut options = Options::new(&dir.join("store"));
    options.gc = Some(GcConfig {
        interval: std::time::Duration::from_secs(1),
        add_protected: None,
    });
    let store = FsStore::load_with_opts(dir.join("store").join("blobs.db"), options).await?;
    // Import as the sidecar does: a temporary tag, replaced by the `bb/<hash>` tag (src/node.rs). A plain
    // `.await` would add a second, persistent tag, and nothing would ever be collected.
    let mut hashes = Vec::new();
    for (path, mode) in [
        (&media, ImportMode::TryReference),
        (&copied_source, ImportMode::Copy),
    ] {
        let options = AddPathOptions {
            path: path.clone(),
            format: BlobFormat::Raw,
            mode,
        };
        let temp = store.add_path_with_opts(options).temp_tag().await?;
        store
            .tags()
            .set(
                format!("bb/{}", temp.hash().to_hex()),
                HashAndFormat::new(temp.hash(), BlobFormat::Raw),
            )
            .await?;
        hashes.push(temp.hash());
    }
    let (referenced, copied) = (hashes[0], hashes[1]);
    // Drop both and let several collections run.
    for hash in [referenced, copied] {
        store.tags().delete(format!("bb/{}", hash.to_hex())).await?;
    }
    store.sync_db().await?;
    tokio::time::sleep(std::time::Duration::from_secs(4)).await;

    // Control: the collector really ran (the copied blob is gone from the store)...
    assert!(!store.has(copied).await?, "the dropped copy was collected");
    assert!(
        !store.has(referenced).await?,
        "the dropped reference was collected"
    );
    // ...and the user's referenced file is untouched.
    assert_eq!(
        fs::read(&media)?,
        original,
        "the folder's file survives garbage collection"
    );
    store.shutdown().await?;
    Ok(())
}
