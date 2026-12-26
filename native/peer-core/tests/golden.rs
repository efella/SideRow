//! Fixed bytes produced by SideRow 1.0.0. If one of these fails, old and new versions can no longer
//! find or trust each other.

mod common;

use mainline::MutableItem;
use serde_json::Value;
use siderow_peer::{
    code,
    disk::sha_hex,
    season::{self, SeasonItem, SeasonManifest},
    storage::{self, Manifest, CHUNK},
};

fn golden() -> Value {
    serde_json::from_str(include_str!("golden.json")).unwrap()
}

#[test]
fn a_room_record_from_1_0_opens_and_its_signature_checks_out() {
    let golden = golden();
    let text = |name: &str| golden["record"][name].as_str().unwrap();
    let raw = code::normalize(text("code")).unwrap();
    let bucket = golden["record"]["bucket"].as_u64().unwrap();
    let keys = code::derive_keys(&raw, bucket);
    assert_eq!(hex::encode(keys.public), text("publicKey"));
    let wire = hex::decode(text("wire")).unwrap();
    let record = code::open(&keys, &wire).expect("the record decrypts");
    assert_eq!((record.node_id.len(), record.secret.len()), (64, 64));

    // Signatures are deterministic, so the same record signed here must match byte for byte.
    let item = MutableItem::new(keys.signing.clone(), &wire, 7, None);
    assert_eq!(hex::encode(item.signature()), text("signature"));
}

#[test]
fn manifests_have_the_same_bytes_and_ids_as_1_0() {
    let golden = golden();
    let expect = |name: &str| {
        let entry = &golden["manifests"][name];
        (entry["json"].as_str().unwrap(), entry["id"].as_str().unwrap())
    };
    let check = |name: &str, bytes: &[u8]| {
        let (json, id) = expect(name);
        assert_eq!(std::str::from_utf8(bytes).unwrap(), json, "{name}");
        assert_eq!(sha_hex(bytes), id, "{name}");
    };
    for name in ["movie", "subtitle"] {
        let manifest: Manifest = serde_json::from_str(expect(name).0).unwrap();
        check(name, &manifest.bytes());
    }
    for name in ["season", "upNext"] {
        let manifest: SeasonManifest = serde_json::from_str(expect(name).0).unwrap();
        check(name, &serde_json::to_vec(&manifest).unwrap());
    }

    // The same files, prepared here.
    let dir = tempfile::tempdir().unwrap();
    let write = |name: &str, data: Vec<u8>| common::write(dir.path().join(name), data);
    let first = write("Şölen.S01E01.mkv", vec![1; CHUNK as usize + 5]);
    let sub = write("Şölen.S01E01.tr.srt", b"1\n".to_vec());
    let second = write("Şölen.S01E02.mkv", vec![2; 9]);
    let modified = std::time::UNIX_EPOCH + std::time::Duration::from_secs(1_700_000_000);
    let file = std::fs::File::options().write(true).open(&second).unwrap();
    file.set_modified(modified).unwrap();
    drop(file);
    let quiet = |_, _| Ok(());
    let movie = storage::prepare(&[first.clone(), sub.clone()], &[], false, &quiet).unwrap();
    check("movie", &movie.bytes());
    check("subtitle", &storage::prepare_subtitle(&sub, None, &quiet).unwrap().bytes());
    let item = |paths: Vec<_>| SeasonItem { paths, names: None, local: None, lazy: None };
    let items = [item(vec![first, sub]), item(vec![second.clone()])];
    check("season", &season::prepare(&items, 0, None, &quiet).unwrap().3);
    let up_next = Some("AB".repeat(32));
    check("upNext", &season::prepare(&[item(vec![second])], 0, up_next, &quiet).unwrap().3);
}
