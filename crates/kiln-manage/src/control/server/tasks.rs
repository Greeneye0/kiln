//! Host tasks (control-port.md section 2.2): a long op answers `{task}` at once and runs on; its progress is pushed
//! on the topic `host.tasks`, and `host.tasks` / `host.task_get` read it.
//!
//! A task is `{id, kind, state: running|done|failed|held, stage, progress, message, result, error, by, started,
//! ended}`. `held`: it ended without doing its work on purpose (an update of an unverified game build waits for a
//! human). Tasks that start, stop or rebuild the server ([`Tasks::start`] with `exclusive`) run one at a time: a second
//! answers `busy` ("a task is under way") and did nothing. The newest 100 finished tasks are kept, in memory only.

use super::{OpError, Subscription};
use crate::control::proto::code;
use futures_util::FutureExt;
use serde_json::{Value, json};
use std::collections::VecDeque;
use std::future::Future;
use std::sync::{Arc, Mutex};
use tokio::sync::mpsc;

/// Finished tasks kept for `host.tasks`.
pub const KEEP: usize = 100;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum TaskState {
    Running,
    Done,
    Failed,
    Held,
}

impl TaskState {
    pub fn as_str(self) -> &'static str {
        match self {
            TaskState::Running => "running",
            TaskState::Done => "done",
            TaskState::Failed => "failed",
            TaskState::Held => "held",
        }
    }
}

#[derive(Debug, Clone)]
struct Task {
    id: String,
    kind: String,
    state: TaskState,
    stage: Option<String>,
    progress: Option<f64>,
    message: Option<String>,
    result: Option<Value>,
    error: Option<OpError>,
    by: String,
    exclusive: bool,
    started: String,
    ended: Option<String>,
}

impl Task {
    fn to_json(&self) -> Value {
        json!({
            "id": self.id, "kind": self.kind, "state": self.state.as_str(), "stage": self.stage, "progress": self.progress,
            "message": self.message, "result": self.result,
            "error": self.error.as_ref().map(|e| json!({"code": e.code, "message": e.message, "detail": e.detail})),
            "by": self.by, "started": self.started, "ended": self.ended,
        })
    }
}

/// How a task ended.
#[derive(Debug, Clone)]
pub enum TaskEnd {
    Done(Value),
    Failed(OpError),
    /// Ended on purpose without doing its work; the message says why and what to do.
    Held(Value, String),
}

impl From<std::result::Result<Value, OpError>> for TaskEnd {
    fn from(r: std::result::Result<Value, OpError>) -> TaskEnd {
        match r {
            Ok(v) => TaskEnd::Done(v),
            Err(e) => TaskEnd::Failed(e),
        }
    }
}

struct State {
    list: VecDeque<Task>,
    subs: Vec<mpsc::Sender<Value>>,
    next: u64,
}

/// The host's tasks.
pub struct Tasks {
    state: Mutex<State>,
}

/// What a running task uses to say how far it is.
#[derive(Clone)]
pub struct TaskHandle {
    tasks: Arc<Tasks>,
    id: String,
}

impl TaskHandle {
    pub fn id(&self) -> &str {
        &self.id
    }

    /// The stage now (`countdown`, `stopping`, `backup`, ...), with a fraction done and a line for people.
    pub fn stage(&self, stage: &str, progress: Option<f64>, message: Option<&str>) {
        self.tasks.update(&self.id, |t| {
            t.stage = Some(stage.to_string());
            t.progress = progress.map(|p| p.clamp(0.0, 1.0));
            if let Some(m) = message {
                t.message = Some(m.to_string());
            }
        });
    }
}

impl Tasks {
    pub fn new() -> Arc<Tasks> {
        Arc::new(Tasks { state: Mutex::new(State { list: VecDeque::new(), subs: Vec::new(), next: 1 }) })
    }

    fn lock(&self) -> std::sync::MutexGuard<'_, State> {
        self.state.lock().unwrap_or_else(|e| e.into_inner())
    }

    /// Starts a task on the current runtime and answers its id at once. `exclusive`: refused with `busy` while
    /// another exclusive task runs (nothing was started).
    pub fn start<F, Fut>(self: &Arc<Self>, kind: &str, by: &str, exclusive: bool, run: F) -> std::result::Result<String, OpError>
    where
        F: FnOnce(TaskHandle) -> Fut,
        Fut: Future<Output = TaskEnd> + Send + 'static,
    {
        let id = {
            let mut st = self.lock();
            if exclusive && let Some(t) = st.list.iter().find(|t| t.exclusive && t.state == TaskState::Running) {
                return Err(OpError::new(code::BUSY, format!("a task is under way ({}, {}); try again when it ends", t.kind, t.id))
                    .with_detail(json!({"task": t.id})));
            }
            let rnd = crate::control::scram::random::<4>().unwrap_or_default();
            let id = format!("t{}-{}", st.next, crate::control::proto::hex(&rnd));
            st.next += 1;
            let t = Task {
                id: id.clone(),
                kind: kind.to_string(),
                state: TaskState::Running,
                stage: None,
                progress: None,
                message: None,
                result: None,
                error: None,
                by: by.to_string(),
                exclusive,
                started: crate::util::now_rfc3339(),
                ended: None,
            };
            st.list.push_front(t.clone());
            notify(&mut st, t.to_json());
            id
        };
        let handle = TaskHandle { tasks: self.clone(), id: id.clone() };
        let fut = run(handle);
        let tasks = self.clone();
        let tid = id.clone();
        tokio::spawn(async move {
            // a task that panics still ends (failed), so it never holds the exclusive place for good
            let end = match std::panic::AssertUnwindSafe(fut).catch_unwind().await {
                Ok(end) => end,
                Err(_) => TaskEnd::Failed(OpError::new(code::INTERNAL, "the task stopped unexpectedly")),
            };
            tasks.finish(&tid, end);
        });
        Ok(id)
    }

    fn update(&self, id: &str, f: impl FnOnce(&mut Task)) {
        let mut st = self.lock();
        let Some(t) = st.list.iter_mut().find(|t| t.id == id) else { return };
        f(t);
        let v = t.to_json();
        notify(&mut st, v);
    }

    fn finish(&self, id: &str, end: TaskEnd) {
        self.update(id, |t| {
            t.ended = Some(crate::util::now_rfc3339());
            match end {
                TaskEnd::Done(v) => {
                    t.state = TaskState::Done;
                    t.progress = Some(1.0);
                    t.result = Some(v);
                }
                TaskEnd::Failed(e) => {
                    t.state = TaskState::Failed;
                    t.message = Some(e.message.clone());
                    t.error = Some(e);
                }
                TaskEnd::Held(v, why) => {
                    t.state = TaskState::Held;
                    t.result = Some(v);
                    t.message = Some(why);
                }
            }
        });
        let mut st = self.lock();
        // keep the running ones and the newest finished ones
        let mut finished = 0;
        st.list.retain(|t| {
            if t.state == TaskState::Running {
                return true;
            }
            finished += 1;
            finished <= KEEP
        });
    }

    /// `host.tasks`: newest first.
    pub fn list(&self) -> Value {
        json!({"tasks": self.lock().list.iter().map(Task::to_json).collect::<Vec<_>>()})
    }

    /// `host.task_get {id}`.
    pub fn get(&self, id: &str) -> Option<Value> {
        self.lock().list.iter().find(|t| t.id == id).map(Task::to_json)
    }

    /// A task by id, waiting until it is no longer running (tests, and ops that chain tasks).
    pub async fn wait(&self, id: &str, timeout: std::time::Duration) -> Option<Value> {
        let end = tokio::time::Instant::now() + timeout;
        loop {
            let t = self.get(id)?;
            if t["state"] != "running" || tokio::time::Instant::now() >= end {
                return Some(t);
            }
            tokio::time::sleep(std::time::Duration::from_millis(20)).await;
        }
    }

    /// The `host.tasks` topic: every change of every task. Subscribers that went away are dropped here too, not only
    /// at the next change: a client that subscribes and unsubscribes over and over while no task runs would otherwise
    /// grow the list without end.
    pub fn subscribe(&self) -> Subscription {
        let (tx, rx) = mpsc::channel(256);
        let mut st = self.lock();
        st.subs.retain(|tx| !tx.is_closed());
        st.subs.push(tx);
        Subscription { rx, guard: None }
    }
}

fn notify(st: &mut State, v: Value) {
    st.subs.retain(|tx| match tx.try_send(v.clone()) {
        Ok(()) => true,
        Err(mpsc::error::TrySendError::Full(_)) => true,
        Err(mpsc::error::TrySendError::Closed(_)) => false,
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::Duration;

    #[tokio::test]
    async fn task_states_and_the_topic() {
        let tasks = Tasks::new();
        let mut sub = tasks.subscribe();
        let (go, wait) = tokio::sync::oneshot::channel::<()>();
        let id = tasks
            .start("host.update", "ann (control port)", true, |h| async move {
                h.stage("steamcmd", Some(0.5), Some("updating the game"));
                let _ = wait.await;
                TaskEnd::Done(json!({"updated": true}))
            })
            .unwrap();
        let first = sub.rx.recv().await.unwrap();
        assert_eq!((first["id"].as_str(), first["state"].as_str(), first["by"].as_str()), (Some(id.as_str()), Some("running"), Some("ann (control port)")));
        let staged = sub.rx.recv().await.unwrap();
        assert_eq!((staged["stage"].as_str(), staged["progress"].as_f64()), (Some("steamcmd"), Some(0.5)));
        // one exclusive task at a time; others run beside it
        let busy = tasks.start("host.restart", "bob", true, |_| async { TaskEnd::Done(Value::Null) }).unwrap_err();
        assert_eq!(busy.code, code::BUSY);
        assert_eq!(busy.detail.unwrap()["task"], id.as_str());
        let side = tasks.start("host.mods_add", "bob", false, |_| async { TaskEnd::Failed(OpError::new(code::REFUSED, "no")) }).unwrap();
        let t = tasks.wait(&side, Duration::from_secs(5)).await.unwrap();
        assert_eq!((t["state"].as_str(), t["error"]["code"].as_str(), t["message"].as_str()), (Some("failed"), Some("refused"), Some("no")));
        go.send(()).unwrap();
        let t = tasks.wait(&id, Duration::from_secs(5)).await.unwrap();
        assert_eq!((t["state"].as_str(), t["result"]["updated"].as_bool()), (Some("done"), Some(true)));
        assert!(t["ended"].is_string());
        // the place is free again
        let held = tasks.start("host.update", "c", true, |_| async { TaskEnd::Held(json!({"notes": ["unverified"]}), "held: unverified build".into()) }).unwrap();
        let t = tasks.wait(&held, Duration::from_secs(5)).await.unwrap();
        assert_eq!((t["state"].as_str(), t["message"].as_str()), (Some("held"), Some("held: unverified build")));
        assert_eq!(tasks.list()["tasks"].as_array().unwrap().len(), 3);
        assert!(tasks.get("nope").is_none());
    }

    #[tokio::test]
    async fn a_task_that_panics_fails_and_frees_its_place() {
        let tasks = Tasks::new();
        let id = tasks.start("host.start", "a", true, |_| async { panic!("boom") }).unwrap();
        let t = tasks.wait(&id, Duration::from_secs(5)).await.unwrap();
        assert_eq!(t["state"], "failed");
        assert!(tasks.start("host.start", "a", true, |_| async { TaskEnd::Done(Value::Null) }).is_ok());
    }

    #[tokio::test]
    async fn subscribers_that_went_away_do_not_pile_up() {
        let tasks = Tasks::new();
        let kept = tasks.subscribe();
        for _ in 0..1000 {
            drop(tasks.subscribe());
        }
        assert_eq!(tasks.lock().subs.len(), 2, "the one kept and the last one");
        drop(kept);
        let _ = tasks.subscribe();
        assert_eq!(tasks.lock().subs.len(), 1);
    }

    #[tokio::test]
    async fn finished_tasks_are_capped() {
        let tasks = Tasks::new();
        for _ in 0..(KEEP + 20) {
            let id = tasks.start("k", "a", false, |_| async { TaskEnd::Done(Value::Null) }).unwrap();
            tasks.wait(&id, Duration::from_secs(5)).await.unwrap();
        }
        assert_eq!(tasks.list()["tasks"].as_array().unwrap().len(), KEEP);
    }
}
