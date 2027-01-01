// SPDX-License-Identifier: GPL-3.0-or-later
//! Downloads, one provider after another (SPEC §8.4; threat model A7).
//!
//! iroh-blobs' own downloader waits for a provider as long as its connection lives, so one that accepts a request and
//! then sends nothing would hold a download up for ever. Here each provider has to keep moving ([`Pace`]): one that
//! doesn't is left for the next, which goes on from what's already here, and is asked last for a while. Nothing larger
//! than what the feed says is taken: a blob by its size, a large file's list of parts by the number of parts, each part
//! by its own size.
//!
//! What's on its way is protected from the store's collector, and for a while after a download failed, so the next try
//! resumes.

use std::collections::HashMap;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex, PoisonError};
use std::time::{Duration, Instant};

use iroh::{Endpoint, EndpointId};
use iroh_blobs::api::TempTag;
use iroh_blobs::api::remote::{GetProgressItem, LocalInfo};
use iroh_blobs::hashseq::HashSeq;
use iroh_blobs::protocol::{ChunkRanges, GetRequest};
use iroh_blobs::store::fs::FsStore;
use iroh_blobs::util::connection_pool::{ConnectionPool, Options};
use iroh_blobs::{Hash, HashAndFormat};
use tokio::sync::{Semaphore, mpsc};
use tokio::task::JoinSet;
use tokio_stream::StreamExt;
use tonic::Status;

use crate::api::v1;
use crate::node::{PART_SIZE, Pace};

/// How long connecting to a provider may take.
const CONNECT_TIMEOUT: Duration = Duration::from_secs(3);

/// How many parts of a large file are on their way at once.
const PARTS_AT_ONCE: usize = 8;

/// How long a provider that stalled is asked last.
const STALLED_FOR: Duration = Duration::from_mins(10);

/// How long a provider that couldn't be reached is asked last.
const UNREACHED_FOR: Duration = Duration::from_mins(1);

/// How long what a failed download left is kept for the next try.
const PARTIAL_FOR: Duration = Duration::from_hours(1);

/// How many failed downloads keep what they left.
const MOST_PARTIAL: usize = 32;

/// Reports a download's progress to the daemon.
#[derive(Debug, Clone)]
pub struct Report {
    sender: mpsc::Sender<Result<v1::FetchProgress, Status>>,
    total: u64,
    done: Arc<AtomicU64>,
}

impl Report {
    /// Reports to `sender` a download of `total` bytes.
    #[must_use]
    pub fn new(sender: mpsc::Sender<Result<v1::FetchProgress, Status>>, total: u64) -> Self {
        Self {
            sender,
            total,
            done: Arc::default(),
        }
    }

    async fn moved(&self, more: u64, provider: EndpointId) -> Result<(), Status> {
        let done = self.done.fetch_add(more, Ordering::Relaxed) + more;
        let status = v1::FetchStatus {
            bytes_done: done,
            bytes_total: self.total,
            provider: provider.as_bytes().to_vec(),
        };
        let item = v1::FetchProgress {
            kind: Some(v1::fetch_progress::Kind::Status(status)),
        };
        self.sender
            .send(Ok(item))
            .await
            .map_err(|_| Status::cancelled("the daemon stopped listening"))
    }
}

#[derive(Debug, Default)]
struct Memory {
    /// Providers that stalled or couldn't be reached, asked last until then.
    last: HashMap<EndpointId, Instant>,
    /// What failed downloads left, protected until then.
    partial: HashMap<Hash, (Instant, TempTag)>,
}

/// One thing to download from any of some providers.
#[derive(Debug, Clone)]
struct Want {
    request: GetRequest,
    /// The most bytes it may be.
    limit: u64,
    /// What it must move within the pace's time.
    at_least: u64,
}

/// Downloads blobs into the store.
#[derive(Debug, Clone)]
pub struct Fetcher {
    store: FsStore,
    pool: ConnectionPool,
    pace: Pace,
    /// Where this device starts among a large file's providers, so that not everyone begins with the same one.
    offset: usize,
    memory: Arc<Mutex<Memory>>,
}

/// What a download brought, protected from the collector. Unless [`Held::tagged`], it stays so for a while.
#[derive(Debug)]
#[must_use = "what was downloaded is collected unless it's tagged"]
pub struct Held {
    tag: Option<TempTag>,
    memory: Arc<Mutex<Memory>>,
}

impl Held {
    /// It has its lasting tag now.
    pub fn tagged(mut self) {
        self.tag = None;
    }
}

impl Drop for Held {
    fn drop(&mut self) {
        let Some(tag) = self.tag.take() else { return };
        let now = Instant::now();
        let mut memory = self.memory.lock().unwrap_or_else(PoisonError::into_inner);
        memory.partial.retain(|_, (until, _)| *until > now);
        if memory.partial.len() >= MOST_PARTIAL {
            let oldest = memory.partial.iter().min_by_key(|(_, (until, _))| *until);
            if let Some(oldest) = oldest.map(|(hash, _)| *hash) {
                memory.partial.remove(&oldest);
            }
        }
        memory.partial.insert(*tag.as_ref(), (now + PARTIAL_FOR, tag));
    }
}

impl Fetcher {
    /// Downloads into `store` over connections of `endpoint`.
    #[must_use]
    pub fn new(store: &FsStore, endpoint: &Endpoint, pace: Pace) -> Self {
        let options = Options {
            connect_timeout: CONNECT_TIMEOUT,
            ..Options::default()
        };
        Self {
            store: store.clone(),
            pool: ConnectionPool::new(endpoint.clone(), iroh_blobs::ALPN, options),
            pace,
            offset: usize::from(endpoint.id().as_bytes()[0]),
            memory: Arc::default(),
        }
    }

    /// Downloads one blob of at most `limit` bytes, from `providers` in their order.
    ///
    /// # Errors
    ///
    /// `RESOURCE_EXHAUSTED` when it's larger, `NOT_FOUND` when no provider sent it, `CANCELLED` when nobody listens to
    /// `report` any more.
    pub async fn blob(
        &self,
        hash: Hash,
        providers: &[EndpointId],
        limit: u64,
        report: Option<&Report>,
    ) -> Result<Held, Status> {
        let held = self.hold(HashAndFormat::raw(hash)).await?;
        let want = Want {
            request: GetRequest::blob(hash),
            limit,
            at_least: self.pace.blob_bytes,
        };
        self.get(&want, &self.in_order(providers, 0), report).await?;
        Ok(held)
    }

    /// Downloads a file of `size` bytes in parts (SPEC §6.8): its list of parts first, then several parts at once. With
    /// `spread`, each part starts with another of `providers`, so they're shared out over all of them (V5d).
    ///
    /// # Errors
    ///
    /// As [`Self::blob`]; `DATA_LOSS` when it isn't the list of a file of this size.
    pub async fn sequence(
        &self,
        root: Hash,
        providers: &[EndpointId],
        size: u64,
        spread: bool,
        report: &Report,
    ) -> Result<(Held, HashSeq), Status> {
        let parts = size.div_ceil(PART_SIZE);
        let held = self.hold(HashAndFormat::hash_seq(root)).await?;
        let list = Want {
            request: GetRequest::blob(root),
            limit: parts * 32,
            at_least: self.pace.blob_bytes,
        };
        self.get(&list, &self.in_order(providers, 0), None).await?;
        let sequence = HashSeq::try_from(self.store.get_bytes(root).await.map_err(internal)?)
            .map_err(|e| Status::data_loss(format!("not a hash sequence: {e}")))?;
        if sequence.len() as u64 != parts {
            return Err(Status::data_loss("not the parts of a file of this size"));
        }

        let slots = Arc::new(Semaphore::new(PARTS_AT_ONCE));
        let mut running = JoinSet::new();
        for child in 0..sequence.len() {
            let before = child as u64 * PART_SIZE;
            let want = Want {
                // Asked for through the list, which is what the provider's access rules know.
                request: GetRequest::builder()
                    .offset(child as u64 + 1, ChunkRanges::all())
                    .build(root),
                limit: PART_SIZE.min(size - before),
                at_least: self.pace.part_bytes,
            };
            let turn = if spread { self.offset + child } else { 0 };
            let (this, providers) = (self.clone(), providers.to_vec());
            let (report, slots) = (report.clone(), Arc::clone(&slots));
            running.spawn(async move {
                let _slot = slots.acquire_owned().await.map_err(internal)?;
                let providers = this.in_order(&providers, turn);
                this.get(&want, &providers, Some(&report)).await
            });
        }
        // The first failure ends the others with the set.
        while let Some(part) = running.join_next().await {
            part.map_err(internal)??;
        }
        Ok((held, sequence))
    }

    async fn get(
        &self,
        want: &Want,
        providers: &[EndpointId],
        report: Option<&Report>,
    ) -> Result<(), Status> {
        let mut failed = None;
        // How much of it was reported: what's here counts, whoever sent it and whenever.
        let mut reported = 0;
        for provider in providers {
            let local = self.local(want).await?;
            if local.is_complete() {
                let here = local.local_bytes();
                if let Some(report) = report {
                    report.moved(here.saturating_sub(reported), *provider).await?;
                }
                return within(here, want.limit);
            }
            let connection = match self.pool.get_or_connect(*provider).await {
                Ok(connection) => connection,
                Err(e) => {
                    self.ask_last(*provider, UNREACHED_FOR);
                    failed = Some(e.to_string());
                    continue;
                }
            };
            match self
                .try_one(connection.clone(), &local, want, *provider, report, &mut reported)
                .await?
            {
                None => return Ok(()),
                Some(reason) => failed = Some(reason),
            }
        }
        // The last one may have sent the end of it just before it failed, and it may have been here all along.
        let local = self.local(want).await?;
        if local.is_complete() {
            return within(local.local_bytes(), want.limit);
        }
        Err(Status::not_found(
            failed.unwrap_or_else(|| "no provider had the blob".to_owned()),
        ))
    }

    async fn local(&self, want: &Want) -> Result<LocalInfo, Status> {
        self.store
            .remote()
            .local_for_request(want.request.clone())
            .await
            .map_err(internal)
    }

    /// Downloads what's missing from one provider. Returns why it failed, if the next one may do better.
    async fn try_one(
        &self,
        connection: iroh::endpoint::Connection,
        local: &LocalInfo,
        want: &Want,
        provider: EndpointId,
        report: Option<&Report>,
        reported: &mut u64,
    ) -> Result<Option<String>, Status> {
        let here = local.local_bytes();
        let mut items = Box::pin(
            self.store
                .remote()
                .execute_get(connection, local.missing())
                .stream(),
        );
        let mut deadline = tokio::time::Instant::now() + self.pace.within;
        let mut counted = 0;
        loop {
            let Ok(item) = tokio::time::timeout_at(deadline, items.next()).await else {
                self.ask_last(provider, STALLED_FOR);
                return Ok(Some("the provider stopped sending".to_owned()));
            };
            match item {
                Some(GetProgressItem::Progress(moved)) => {
                    // Dropping the stream stops the download.
                    within(here + moved, want.limit)?;
                    if let Some(report) = report {
                        report
                            .moved((here + moved).saturating_sub(*reported), provider)
                            .await?;
                    }
                    *reported = (*reported).max(here + moved);
                    if moved.saturating_sub(counted) >= want.at_least {
                        counted = moved;
                        deadline = tokio::time::Instant::now() + self.pace.within;
                    }
                }
                Some(GetProgressItem::Done(_)) => return Ok(None),
                Some(GetProgressItem::Error(e)) => return Ok(Some(e.to_string())),
                None => return Ok(Some("the download ended early".to_owned())),
            }
        }
    }

    /// The providers, starting with the one whose `turn` it is; those that failed a short while ago last.
    fn in_order(&self, providers: &[EndpointId], turn: usize) -> Vec<EndpointId> {
        let now = Instant::now();
        let memory = self.memory.lock().unwrap_or_else(PoisonError::into_inner);
        let (mut first, last): (Vec<_>, Vec<_>) = providers
            .iter()
            .partition(|p| memory.last.get(*p).is_none_or(|until| *until <= now));
        if !first.is_empty() {
            let turn = turn % first.len();
            first.rotate_left(turn);
        }
        first.extend(last);
        first
    }

    fn ask_last(&self, provider: EndpointId, how_long: Duration) {
        let now = Instant::now();
        let mut memory = self.memory.lock().unwrap_or_else(PoisonError::into_inner);
        memory.last.retain(|_, until| *until > now);
        let until = memory.last.entry(provider).or_insert(now);
        *until = (*until).max(now + how_long);
    }

    async fn hold(&self, value: HashAndFormat) -> Result<Held, Status> {
        let tag = self.store.tags().temp_tag(value).await.map_err(internal)?;
        let mut memory = self.memory.lock().unwrap_or_else(PoisonError::into_inner);
        memory.partial.remove(&value.hash);
        drop(memory);
        Ok(Held {
            tag: Some(tag),
            memory: Arc::clone(&self.memory),
        })
    }
}

fn within(size: u64, limit: u64) -> Result<(), Status> {
    if size > limit {
        Err(Status::resource_exhausted("the blob is larger than expected"))
    } else {
        Ok(())
    }
}

fn internal(error: impl std::fmt::Display) -> Status {
    Status::internal(error.to_string())
}
