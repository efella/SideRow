//! Opening a port on the router, when that can help.
//!
//! A mapped port helps if the router has a public address. Behind a second NAT, such as the one
//! many internet providers run, nobody can reach it. It even does harm there: the router starts to
//! send from the mapped port, so the public address the other side was told no longer works and a
//! direct path never opens. Routers don't say which kind they are, so a spare port is mapped first
//! to see the address it gets.

use std::{
    net::{Ipv4Addr, UdpSocket},
    num::NonZeroU16,
    time::Duration,
};

use portmapper::{Client, Config};
use tokio::time::{sleep, timeout};

/// Starts mapping `port`. The mapping is renewed until the client is dropped.
pub fn map(port: NonZeroU16) -> Client {
    let client = Client::new(Config::default());
    client.update_local_port(port);
    client.procure_mapping();
    client
}

/// Whether the router can map ports and has an address the internet can reach.
pub async fn is_reachable() -> bool {
    let Ok(spare) = UdpSocket::bind((Ipv4Addr::UNSPECIFIED, 0)) else { return false };
    let Some(port) = spare.local_addr().ok().and_then(|a| NonZeroU16::new(a.port())) else {
        return false;
    };
    let client = map(port);
    let mut external = client.watch_external_address();
    let found = timeout(Duration::from_secs(4), external.wait_for(Option::is_some)).await;
    let public = matches!(found, Ok(Ok(addr)) if addr.is_some_and(|a| is_public(*a.ip())));
    client.deactivate();
    // Dropping the client ends its task, which still has to take the mapping back.
    tokio::spawn(async move {
        sleep(Duration::from_secs(2)).await;
        drop((client, spare));
    });
    public
}

fn is_public(ip: Ipv4Addr) -> bool {
    let [a, b, c, _] = ip.octets();
    let shared = a == 100 && (64..128).contains(&b);
    let reserved =
        a == 0 || a >= 240 || (a, b, c) == (192, 0, 0) || (a == 198 && (b == 18 || b == 19));
    !(ip.is_private()
        || ip.is_loopback()
        || ip.is_link_local()
        || ip.is_multicast()
        || ip.is_documentation()
        || shared
        || reserved)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn an_address_behind_another_nat_is_not_public() {
        for ip in [
            "10.92.168.44",
            "192.168.1.1",
            "172.20.10.1",
            "100.64.0.1",
            "100.127.255.254",
            "169.254.1.1",
            "0.0.0.0",
            "192.0.0.4",
        ] {
            assert!(!is_public(ip.parse().unwrap()), "{ip}");
        }
        for ip in ["8.8.8.8", "100.63.0.1", "100.128.0.1", "172.32.0.1", "192.169.1.1"] {
            assert!(is_public(ip.parse().unwrap()), "{ip}");
        }
    }
}
