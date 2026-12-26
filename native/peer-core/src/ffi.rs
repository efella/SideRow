//! The C interface the desktop app loads.
//!
//! Rules for the caller:
//! * `siderow_peer_create` returns a handle, or null if the engine could not start.
//! * Each handle goes to `siderow_peer_destroy` exactly once, and is not used after that.
//! * Events arrive on an engine thread, one at a time. The bytes are UTF-8 without a terminator
//!   and belong to the engine: they are valid only until the callback returns.
//! * No event arrives after `siderow_peer_destroy` returns, so the context can be freed then.
//! * All functions may be called from inside the callback.

use std::{
    ffi::c_void,
    panic::{catch_unwind, AssertUnwindSafe},
    slice,
    sync::{
        atomic::{AtomicBool, Ordering::SeqCst},
        Arc, Mutex, PoisonError,
    },
    thread::{self, ThreadId},
    time::Duration,
};

use crate::engine::Engine;

pub type EventCallback = unsafe extern "C" fn(context: *mut c_void, data: *const u8, length: usize);

/// Bumped whenever this interface changes, so a mismatched library fails at load, not later.
pub const ABI_VERSION: u32 = 1;

struct Target {
    callback: EventCallback,
    context: *mut c_void,
}

// SAFETY: the context is only ever handed back to the caller's callback, and the caller promises
// that its callback can run on any thread.
unsafe impl Send for Target {}

/// Delivers events while open. `close` waits for a callback that is running on another thread.
struct Outlet {
    target: Mutex<Option<Target>>,
    /// The thread inside the callback right now, so that a call from within it cannot deadlock.
    inside: Mutex<Option<ThreadId>>,
    closed: AtomicBool,
}

impl Outlet {
    fn deliver(&self, event: &str) {
        let target = self.target.lock().unwrap_or_else(PoisonError::into_inner);
        let Some(target) = target.as_ref().filter(|_| !self.closed.load(SeqCst)) else {
            return;
        };
        self.set_inside(Some(thread::current().id()));
        // SAFETY: the caller keeps the callback and context valid until `destroy` returns. Before
        // it returns, `destroy` either takes the target out under this lock, or runs inside this
        // very call and has set `closed`.
        unsafe { (target.callback)(target.context, event.as_ptr(), event.len()) };
        self.set_inside(None);
    }

    fn set_inside(&self, thread: Option<ThreadId>) {
        *self.inside.lock().unwrap_or_else(PoisonError::into_inner) = thread;
    }

    fn is_inside(&self) -> bool {
        let inside = self.inside.lock().unwrap_or_else(PoisonError::into_inner);
        *inside == Some(thread::current().id())
    }

    fn close(&self) {
        self.closed.store(true, SeqCst);
        // The engine thread cannot wait for itself. It delivers nothing more once it sees `closed`.
        if self.is_inside() {
            return;
        }
        *self.target.lock().unwrap_or_else(PoisonError::into_inner) = None;
    }
}

pub struct Peer {
    engine: Engine,
    outlet: Arc<Outlet>,
}

#[no_mangle]
pub extern "C" fn siderow_peer_abi_version() -> u32 {
    ABI_VERSION
}

/// # Safety
/// `callback` must be a valid function that is safe to call from any thread with `context`, until
/// `siderow_peer_destroy` has returned.
#[no_mangle]
pub unsafe extern "C" fn siderow_peer_create(
    callback: Option<EventCallback>,
    context: *mut c_void,
) -> *mut Peer {
    let Some(callback) = callback else {
        return std::ptr::null_mut();
    };
    let outlet = Arc::new(Outlet {
        target: Mutex::new(Some(Target { callback, context })),
        inside: Mutex::new(None),
        closed: AtomicBool::new(false),
    });
    let sink = {
        let outlet = outlet.clone();
        Arc::new(move |event: &str| outlet.deliver(event))
    };
    match catch_unwind(AssertUnwindSafe(|| Engine::start(sink))) {
        Ok(Ok(engine)) => Box::into_raw(Box::new(Peer { engine, outlet })),
        _ => std::ptr::null_mut(),
    }
}

/// Queues one JSON command. Returns false if it was not valid UTF-8 or the engine has stopped.
///
/// # Safety
/// `peer` must be a live handle, and `data` must point to `length` readable bytes.
#[no_mangle]
pub unsafe extern "C" fn siderow_peer_send(
    peer: *const Peer,
    data: *const u8,
    length: usize,
) -> bool {
    // SAFETY: guaranteed by the caller. Null is still checked, because it is a likely mistake.
    let Some(peer) = (unsafe { peer.as_ref() }) else {
        return false;
    };
    if data.is_null() || length > isize::MAX as usize {
        return false;
    }
    // SAFETY: non-null, in range, and readable for the duration of this call.
    let bytes = unsafe { slice::from_raw_parts(data, length) };
    let Ok(command) = std::str::from_utf8(bytes) else {
        return false;
    };
    catch_unwind(AssertUnwindSafe(|| peer.engine.send(command.to_owned()))).unwrap_or(false)
}

/// Leaves the room and frees the handle, waiting up to `wait_ms` for connections to close.
///
/// # Safety
/// `peer` must come from `siderow_peer_create` and must not be used again, on any thread.
#[no_mangle]
pub unsafe extern "C" fn siderow_peer_destroy(peer: *mut Peer, wait_ms: u32) {
    if peer.is_null() {
        return;
    }
    // SAFETY: the caller gives up ownership of a pointer made by `Box::into_raw`.
    let peer = unsafe { Box::from_raw(peer) };
    let _ = catch_unwind(AssertUnwindSafe(move || {
        let Peer { engine, outlet } = *peer;
        let wait = if outlet.is_inside() { 0 } else { wait_ms };
        outlet.close();
        engine.stop(Duration::from_millis(wait.into()));
    }));
}
