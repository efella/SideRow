//! How connections use the network, and whether one is really direct.
//!
//! iroh keeps the relay connection open as a backup after it finds a direct path, and its
//! "selected path" can be briefly unset while paths change. So the question asked here is only
//! "is a direct path open right now?". iroh lists a path once data has arrived over it.

use futures_util::StreamExt;
use iroh::{
    endpoint::{Connection, QuicTransportConfig},
    TransportAddr,
};

/// Keeps packets at the 1200 bytes every network has to carry. iroh would try larger ones, and some
/// phone networks let its test packet through but drop most of the real ones. It then takes iroh 15
/// to 40 seconds to go back, and next to nothing arrives in that time.
pub fn transport() -> QuicTransportConfig {
    QuicTransportConfig::builder().mtu_discovery_config(None).build()
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum Route {
    #[default]
    Connecting,
    Relay,
    Direct,
}

impl Route {
    pub fn as_str(self) -> &'static str {
        match self {
            Route::Connecting => "Connecting",
            Route::Relay => "Relay",
            Route::Direct => "Direct",
        }
    }
}

/// Classifies a set of open paths, given as `(is direct, is relay)`.
pub fn classify(open: impl IntoIterator<Item = (bool, bool)>) -> Route {
    let mut route = Route::Connecting;
    for (direct, relay) in open {
        if direct {
            return Route::Direct;
        }
        if relay {
            route = Route::Relay;
        }
    }
    route
}

/// The host's one-line answer for a whole room.
pub fn combine(routes: impl IntoIterator<Item = Route>) -> &'static str {
    let (mut direct, mut relay) = (false, false);
    for route in routes {
        direct |= route == Route::Direct;
        relay |= route == Route::Relay;
    }
    match (direct, relay) {
        (true, true) => "Mixed",
        (true, false) => "Direct",
        (false, true) => "Relay",
        (false, false) => "Connecting",
    }
}

pub fn route_of(conn: &Connection) -> Route {
    classify(conn.paths().iter().map(|p| (p.is_ip(), p.is_relay())))
}

/// The address this side sees the other at. The other side uses it as a hint for its own public
/// address when it opens a file connection.
pub fn observed_address(conn: &Connection) -> Option<String> {
    let paths = conn.paths();
    let mut direct: Option<String> = None;
    for path in paths.iter() {
        if let TransportAddr::Ip(addr) = path.remote_addr() {
            if path.is_selected() || direct.is_none() {
                direct = Some(addr.to_string());
            }
        }
    }
    direct
}

/// Calls `changed` with the current route, then again on every change until the connection ends.
pub async fn watch(conn: Connection, changed: impl Fn(Route)) {
    // Subscribe before the first read, so a change in between is seen by one or the other.
    let mut events = conn.path_events();
    let mut current = route_of(&conn);
    #[cfg(feature = "test-hooks")]
    log_address(&conn);
    changed(current);
    // The event itself is only a wake-up. Reading the list again is also right after `Lagged`.
    while events.next().await.is_some() {
        #[cfg(feature = "test-hooks")]
        log_address(&conn);
        let next = route_of(&conn);
        if next != current {
            current = next;
            changed(next);
        }
    }
}

/// For run.py, which checks that "Direct" did not go through a VPN both computers share.
#[cfg(feature = "test-hooks")]
fn log_address(conn: &Connection) {
    eprintln!("path {}", observed_address(conn).unwrap_or_default());
}

#[cfg(test)]
mod tests {
    use super::*;

    const IP: (bool, bool) = (true, false);
    const RELAY: (bool, bool) = (false, true);

    #[test]
    fn a_backup_relay_does_not_hide_a_direct_path() {
        assert_eq!(classify([RELAY, IP]), Route::Direct);
        assert_eq!(classify([IP, RELAY]), Route::Direct);
        assert_eq!(classify([IP]), Route::Direct);
    }

    #[test]
    fn relay_means_relay_only() {
        assert_eq!(classify([RELAY]), Route::Relay);
        assert_eq!(classify([]), Route::Connecting);
    }

    #[test]
    fn a_host_sees_mixed_routes_as_mixed() {
        use Route::*;
        assert_eq!(combine([Direct, Direct]), "Direct");
        assert_eq!(combine([Direct, Relay]), "Mixed");
        assert_eq!(combine([Relay, Connecting]), "Relay");
        assert_eq!(combine([]), "Connecting");
    }
}
