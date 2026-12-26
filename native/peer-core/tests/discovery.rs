//! Room codes over a private Mainline DHT on this computer.

use std::{cell::RefCell, rc::Rc, time::Duration};

use mainline::{Dht, MutableItem, Testnet};
use siderow_peer::{
    code::{self, RoomRecord},
    discovery::{now_ms, resolve, Publisher, Status},
};
use tokio::task::LocalSet;

fn record(node: &str) -> RoomRecord {
    RoomRecord::new(node.repeat(32), String::new(), vec!["10.0.0.5:4433".into()], "cd".repeat(32))
}

fn run<F: std::future::Future<Output = ()>>(test: F) {
    let runtime =
        tokio::runtime::Builder::new_multi_thread().worker_threads(2).enable_all().build();
    LocalSet::new().block_on(&runtime.unwrap(), test);
}

#[test]
fn a_published_code_is_found_and_other_codes_are_not() {
    let net = Testnet::builder(10).build().unwrap();
    let nodes = net.bootstrap.clone();
    run(async {
        let mut publisher = Publisher::new(Some(nodes.clone()));
        let seen = Rc::new(RefCell::new(Vec::new()));
        let publish = |publisher: &mut Publisher, code: &str, node: &'static str| {
            let seen = seen.clone();
            let notify = Rc::new(move |status| seen.borrow_mut().push(status));
            publisher.publish(code, Rc::new(move || record(node)), notify);
        };
        let wait = |count: usize| {
            let seen = seen.clone();
            async move {
                for _ in 0..200 {
                    let published = Status::Published { again: false };
                    if seen.borrow().iter().filter(|s| **s == published).count() == count {
                        return;
                    }
                    tokio::time::sleep(Duration::from_millis(100)).await;
                }
                panic!("not published: {:?}", seen.borrow());
            }
        };
        let (first, second) = (code::generate(), code::generate());
        publish(&mut publisher, &first, "ab");
        wait(1).await;
        assert_eq!(seen.borrow()[0], Status::Publishing);
        assert_eq!(resolve(&first.to_lowercase(), Some(nodes.clone())).await, Some(record("ab")));
        assert_eq!(resolve(&second, Some(nodes.clone())).await, None);
        // A new code for the same room.
        publish(&mut publisher, &second, "ab");
        wait(2).await;
        assert_eq!(resolve(&second, Some(nodes)).await, Some(record("ab")));
    });
}

#[test]
fn a_code_from_the_last_hour_still_works_and_forged_records_are_ignored() {
    let net = Testnet::builder(10).build().unwrap();
    let nodes = net.bootstrap.clone();
    run(async {
        let local = std::net::Ipv4Addr::LOCALHOST;
        let client =
            Dht::builder().bootstrap(&nodes).bind_address(local).build().unwrap().as_async();
        let raw = "1100ABCDEFGH";
        let hour = code::hour_bucket(now_ms());
        let earlier = code::derive_keys(raw, hour - 1);
        let value = code::seal(&earlier, &record("ab")).unwrap();
        let item = MutableItem::new(earlier.signing.clone(), &value, 1, None);
        client.put_mutable(item, None).await.unwrap();
        // Something else stored under the current hour's key must not hide the real record.
        let current = code::derive_keys(raw, hour);
        let junk = MutableItem::new(current.signing.clone(), &[1; 80], 9, None);
        client.put_mutable(junk, None).await.unwrap();
        assert_eq!(resolve(raw, Some(nodes)).await, Some(record("ab")));
    });
}
