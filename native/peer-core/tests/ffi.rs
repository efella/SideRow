//! The C interface, called the way the desktop app calls it.

mod common;

use std::{
    ffi::c_void,
    ptr::null_mut,
    sync::{
        atomic::{AtomicBool, AtomicPtr, AtomicUsize, Ordering::SeqCst},
        mpsc, Mutex,
    },
    time::Duration,
};

use serde_json::{json, Value};
use siderow_peer::ffi::{
    siderow_peer_abi_version, siderow_peer_create, siderow_peer_destroy, siderow_peer_send, Peer,
    ABI_VERSION,
};

struct Context {
    events: Mutex<mpsc::Sender<Value>>,
    freed: AtomicBool,
}

unsafe extern "C" fn collect(context: *mut c_void, data: *const u8, length: usize) {
    let context = unsafe { &*context.cast::<Context>() };
    assert!(!context.freed.load(SeqCst), "an event arrived after destroy");
    let bytes = unsafe { std::slice::from_raw_parts(data, length) };
    let _ = context.events.lock().unwrap().send(serde_json::from_slice(bytes).unwrap());
}

struct Client {
    peer: *mut Peer,
    context: Box<Context>,
    events: mpsc::Receiver<Value>,
}

impl Client {
    fn new(options: Value) -> Self {
        let (tx, events) = mpsc::channel();
        let context = Box::new(Context { events: Mutex::new(tx), freed: AtomicBool::new(false) });
        let raw = std::ptr::from_ref(&*context).cast_mut().cast();
        let peer = unsafe { siderow_peer_create(Some(collect), raw) };
        assert!(!peer.is_null());
        let client = Self { peer, context, events };
        assert!(client.send(&options.to_string()));
        client
    }

    fn send(&self, text: &str) -> bool {
        unsafe { siderow_peer_send(self.peer, text.as_ptr(), text.len()) }
    }

    fn wait(&self, name: &str) -> Value {
        loop {
            let mut event = self.events.recv_timeout(Duration::from_secs(20)).expect(name);
            if event["event"] == name {
                return event["value"].take();
            }
        }
    }

    fn destroy(self) {
        unsafe { siderow_peer_destroy(self.peer, 3000) };
        self.context.freed.store(true, SeqCst);
        std::thread::sleep(Duration::from_millis(100));
    }
}

#[test]
fn two_peers_meet_through_the_c_interface() {
    assert_eq!(siderow_peer_abi_version(), ABI_VERSION);
    let start =
        json!({"op": "start", "local": true, "host": true, "knockToJoin": false, "name": "Şölen"});
    let host = Client::new(start);
    let code = host.wait("invite");
    let guest = Client::new(json!({"op": "start", "local": true, "code": code, "name": "Guest"}));
    assert_eq!(host.wait("connected"), guest.wait("connected"));
    let roster = guest.wait("roster");
    assert_eq!(roster["members"][0]["name"], "Şölen");
    guest.destroy();
    host.wait("lost");
    host.destroy();
}

#[test]
fn bad_calls_are_refused_and_bad_commands_do_no_harm() {
    unsafe {
        assert!(siderow_peer_create(None, null_mut()).is_null());
        siderow_peer_destroy(null_mut(), 0);
        assert!(!siderow_peer_send(std::ptr::null(), b"{}".as_ptr(), 2));
    }
    let client = Client::new(json!({"op": "start", "local": true, "host": true}));
    unsafe {
        assert!(!siderow_peer_send(client.peer, std::ptr::null(), 4));
        assert!(!siderow_peer_send(client.peer, [0xffu8, 0xfe].as_ptr(), 2));
    }
    for text in ["", "nonsense", "[]", "{}", r#"{"op":5}"#, r#"{"op":"unknown"}"#] {
        client.send(text);
    }
    client.wait("invite");
    client.send(r#"{"op":"renewInvite"}"#);
    client.wait("invite");
    client.destroy();
}

#[test]
fn rooms_can_be_opened_and_closed_quickly() {
    for i in 0..12 {
        let client = Client::new(json!({"op": "start", "local": true, "host": true}));
        if i % 3 == 0 {
            client.wait("invite");
        }
        client.destroy();
    }
}

static HANDLE: AtomicPtr<Peer> = AtomicPtr::new(null_mut());
static CALLS: AtomicUsize = AtomicUsize::new(0);

unsafe extern "C" fn destroy_from_inside(_: *mut c_void, _: *const u8, _: usize) {
    let peer = HANDLE.swap(null_mut(), SeqCst);
    if !peer.is_null() {
        unsafe { siderow_peer_destroy(peer, 5000) };
        CALLS.fetch_add(1, SeqCst);
    } else {
        CALLS.fetch_add(100, SeqCst);
    }
}

#[test]
fn a_peer_can_be_destroyed_from_its_own_callback() {
    let peer = unsafe { siderow_peer_create(Some(destroy_from_inside), null_mut()) };
    HANDLE.store(peer, SeqCst);
    let start = json!({"op": "start", "local": true, "host": true}).to_string();
    assert!(unsafe { siderow_peer_send(peer, start.as_ptr(), start.len()) });
    std::thread::sleep(Duration::from_secs(2));
    assert_eq!(CALLS.load(SeqCst), 1, "exactly one event, and no deadlock");
}
