//! One offer sent to several guests at once.

use std::{
    cell::{Cell, RefCell},
    path::PathBuf,
    rc::Rc,
};

use futures_util::{
    future::{LocalBoxFuture, Shared},
    FutureExt,
};
use indexmap::{IndexMap, IndexSet};
use serde_json::{json, Value};
use tokio::{sync::oneshot, task::spawn_local};

use crate::{
    bulk::Plan,
    error::{Fail, Res, CANCELLED},
    storage::FileEntry,
};

pub type NextFile = (PathBuf, FileEntry);
pub type SharedFuture<T> = Shared<LocalBoxFuture<'static, Res<T>>>;
type Prepare = Box<dyn FnOnce() -> LocalBoxFuture<'static, Res<NextFile>>>;

struct Step {
    index: usize,
    prepare: Prepare,
}

/// Prepares each file once for the whole group, and holds the next episode back until everyone
/// has the current one, because only one prepared video exists at a time.
pub struct SharedOffer {
    pub group: bool,
    pub temporary: bool,
    pub announced: Cell<bool>,
    ids: RefCell<IndexSet<String>>,
    pub status: RefCell<IndexMap<String, Value>>,
    plan: RefCell<Option<SharedFuture<Rc<Plan>>>>,
    waiting: RefCell<IndexMap<String, oneshot::Sender<Res<NextFile>>>>,
    step: RefCell<Option<Step>>,
    pub pending: RefCell<Option<(usize, oneshot::Sender<PathBuf>)>>,
    on_release: Box<dyn Fn(&str)>,
}

impl SharedOffer {
    pub fn new(ids: Vec<String>, temporary: bool, on_release: Box<dyn Fn(&str)>) -> Rc<Self> {
        Rc::new(Self {
            group: ids.len() > 1,
            temporary,
            announced: Cell::default(),
            ids: RefCell::new(ids.into_iter().collect()),
            status: RefCell::default(),
            plan: RefCell::default(),
            waiting: RefCell::default(),
            step: RefCell::default(),
            pending: RefCell::default(),
            on_release,
        })
    }

    pub fn is_empty(&self) -> bool {
        self.ids.borrow().is_empty()
    }

    pub fn once(
        &self,
        prepare: impl FnOnce() -> LocalBoxFuture<'static, Res<Rc<Plan>>>,
    ) -> SharedFuture<Rc<Plan>> {
        self.plan
            .borrow_mut()
            .get_or_insert_with(|| prepare().shared())
            .clone()
    }

    pub fn current_plan(&self) -> Option<SharedFuture<Rc<Plan>>> {
        self.plan.borrow().clone()
    }

    /// Resolves once every remaining guest has asked for episode `index` and it is ready.
    pub fn next(
        &self,
        id: &str,
        index: usize,
        prepare: Prepare,
    ) -> oneshot::Receiver<Res<NextFile>> {
        let (tx, rx) = oneshot::channel();
        if !self.ids.borrow().contains(id) {
            let _ = tx.send(Err(CANCELLED));
            return rx;
        }
        {
            let mut step = self.step.borrow_mut();
            let step = step.get_or_insert(Step { index, prepare });
            if step.index != index {
                let _ = tx.send(Err(Fail::Message("Invalid transfer sequence")));
                return rx;
            }
        }
        self.waiting.borrow_mut().insert(id.to_owned(), tx);
        self.advance_when_ready();
        rx
    }

    /// Takes a guest out of the group. Declines, kicks and cancellations all end up here.
    pub fn release(&self, id: &str) {
        if !self.ids.borrow_mut().shift_remove(id) {
            return;
        }
        if let Some(tx) = self.waiting.borrow_mut().shift_remove(id) {
            let _ = tx.send(Err(CANCELLED));
        }
        (self.on_release)(id);
        self.advance_when_ready();
    }

    fn advance_when_ready(&self) {
        let (left, asked) = (self.ids.borrow().len(), self.waiting.borrow().len());
        if left == 0 || left != asked {
            return;
        }
        let Some(step) = self.step.take() else { return };
        let waiting = self.waiting.take();
        spawn_local(async move {
            let result = (step.prepare)().await;
            for (_, tx) in waiting {
                let _ = tx.send(result.clone());
            }
        });
    }

    /// The combined progress shown to the host, or `None` when no guest is still active.
    pub fn aggregate(&self) -> Option<Value> {
        let status = self.status.borrow();
        let state = |t: &Value| t["state"].as_str().unwrap_or_default().to_owned();
        let number = |t: &Value, name: &str| t[name].as_u64().unwrap_or(0);
        let active: Vec<&Value> = status
            .values()
            .filter(|t| !matches!(state(t).as_str(), "idle" | "sent"))
            .collect();
        let gates: Vec<&&Value> = active.iter().filter(|t| t["canRelay"] == true).collect();
        let first = gates
            .first()
            .copied()
            .or_else(|| active.iter().find(|t| state(t) == "moving"))
            .or_else(|| active.first())?;
        let routes: IndexSet<&str> = active
            .iter()
            .filter_map(|t| t["route"].as_str())
            .filter(|r| !r.is_empty())
            .collect();
        let route = match routes.len() {
            0 => "",
            1 => routes[0],
            _ => "Direct + Relay",
        };
        let mut combined = (**first).clone();
        let relay_bytes: u64 = gates
            .iter()
            .map(|t| number(t, "total").saturating_sub(number(t, "done")))
            .sum();
        combined["total"] = json!(status.values().map(|t| number(t, "total")).sum::<u64>());
        combined["done"] = json!(status.values().map(|t| number(t, "done")).sum::<u64>());
        combined["relayBytes"] = json!(relay_bytes);
        combined["route"] = json!(route);
        combined["speed"] = json!(active.iter().map(|t| number(t, "speed")).sum::<u64>());
        combined["downloads"] = json!(active
            .iter()
            .filter(|t| matches!(state(t).as_str(), "moving" | "queued" | "connecting"))
            .count());
        Some(combined)
    }
}
