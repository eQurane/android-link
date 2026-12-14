use android_link_slint::{
    adb::*, core::*, diagnostics::*, process::*, scrcpy, storage::Store, transfers::*,
};
use std::{fs, path::PathBuf, sync::OnceLock, time::Duration};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio_util::sync::CancellationToken;
const IP: &str = "192.168.1.24:37821";
const MDNS: &str = "pixel._adb-tls-connect._tcp";
const BOTH: &str = "192.168.1.24:37821 device model:Pixel_9_Pro transport_id:1\npixel._adb-tls-connect._tcp device model:Pixel_9_Pro transport_id:2";
fn fake() -> Tools {
    static BIN: OnceLock<PathBuf> = OnceLock::new();
    let path = BIN
        .get_or_init(|| {
            let path = PathBuf::from(env!("CARGO_TARGET_TMPDIR")).join("fake.exe");
            assert!(
                std::process::Command::new("rustc")
                    .args(["--edition=2024", "tests/fixture/main.rs", "-o"])
                    .arg(&path)
                    .status()
                    .unwrap()
                    .success()
            );
            path
        })
        .clone();
    Tools {
        adb: path.clone(),
        scrcpy: path,
        help: "--keep-active".into(),
        ..Default::default()
    }
}
fn request() -> LaunchRequest {
    LaunchRequest {
        serial: IP.into(),
        profile: Profiles::default().all()[1].clone(),
        audio: None,
        awake: None,
        display: None,
        package: None,
    }
}
macro_rules! cases {
    ($fun:expr; $($name:ident: $arg:expr),+ $(,)?) => {$(
    #[test]fn $name(){assert!(($fun)($arg));}
    )+}
}
cases!(|s|address(s).is_some();v6_scope:"[fe80::1%3]:3333",v6:"[::1]:65535",v4:"192.168.0.2:123");
cases!(|s|address(s).is_none();bad_ip:"256.1.1.2:80",dns:"host:90",overflow:"1.2.3.4:65536",zero:"127.0.0.1:0",newline:"127.0.0.1:22\n");
cases!(|s|validate_flag(s).is_err();serial:"--ser",app:"--start-app=com.example",kill:"--kill-adb",tcp:"--tcpip",zero_size:"--new-display=0x720",multiple:"--opt=a\r\n--s",nul:"--bad=x\0",short:"-s");
cases!(|s|name(s).is_err();com:"COM1.jpg",dev:"nul",aux:"aux .log",colon:"foo:bar",dot:"name.",slash:"/",space:"x ",parent:"..");
#[test]
fn quote_remote() {
    assert_eq!(quote("a'b $x; echo"), r"'a'\''b $x; echo'")
}
#[test]
fn selection() {
    let d = devices(
        "List of devices attached\none device model:Pixel_9 transport_id:2\nabc unauthorized\nx offline\n192.168.0.2:31337 device\nusb recovery",
    );
    assert_eq!(d.len(), 5);
    assert_eq!(d[0].name, "Pixel 9");
    assert_eq!(d[3].link(), "Wi-Fi");
    assert_eq!(select(&d, ""), "");
    assert_eq!(select(&d, "one"), "one");
    assert_eq!(select(&d[..3], "abc"), "one");
    assert!(devices("List of devices attached\n").is_empty())
}
#[test]
fn mdns() {
    let list = services(
        "id _adb-tls-connect._tcp. 10.0.0.1:1234\nid _adb-tls-connect._tcp. 10.0.0.1:1234\nid _adb-tls-pairing._tcp.local. [::1]:4532",
    );
    assert_eq!(list.len(), 2);
    assert!(
        matching(
            &devices("id._adb-tls-connect._tcp. device"),
            "10.0.0.1:1234",
            &list
        )
        .is_some()
    )
}
#[test]
fn launch() {
    let mut r = request();
    r.profile.extra_flags = vec![
        "--new-display=720x1280/240".into(),
        "--window-title=Мой телефон".into(),
    ];
    assert_eq!(
        r.args().unwrap()[1..],
        [
            "--pause-on-exit=false",
            "--video-codec=h264",
            "--video-bit-rate=8M",
            "--max-size=1080",
            "--max-fps=60",
            "--window-title=Мой телефон"
        ]
    );
    r.package = Some("com.app".into());
    assert!(r.args().unwrap().ends_with(&[
        "--new-display=720x1280/240".into(),
        "--start-app=com.app".into()
    ]));
    r.audio = Some(false);
    r.display = Some(display("", "360").unwrap());
    let args = r.args().unwrap();
    assert!(args.contains(&"--no-audio".into()));
    assert!(args.contains(&"--new-display=/360".into()));
    assert_eq!(
        args.iter()
            .filter(|a| a.starts_with("--new-display"))
            .count(),
        1
    );
    assert_eq!(display("1280 х 720", "").unwrap(), "--new-display=1280x720")
}
#[test]
fn awake() {
    let mut r = request();
    for stored in [false, true] {
        if stored {
            r.profile.extra_flags.push("--keep-active".into())
        }
        for override_value in [None, Some(true), Some(false)] {
            r.awake = override_value;
            assert_eq!(
                r.args()
                    .unwrap()
                    .iter()
                    .filter(|s| *s == "--keep-active")
                    .count(),
                usize::from(override_value.unwrap_or(stored))
            )
        }
    }
}
#[test]
fn applications() {
    let d = parse_apps(&format!(
        "noise\n\x1b[32m[server] INFO: List of apps:\x1b[0m\n - {:30} org.test.mail\n * Имя длиннее тридцати символов приложения\n{:34}com.test.long",
        "Почта", ""
    ));
    assert_eq!(d.len(), 2);
    assert!(
        d.iter()
            .any(|a| a.name == "Почта" && a.package == "org.test.mail")
    );
    assert!(d.iter().any(|a| a.package == "com.test.long"))
}
#[test]
fn profiles() {
    let tmp = tempfile::tempdir().unwrap();
    let root = tmp.path().to_owned();
    let mut store = Store::open(root.clone());
    let mut data = Profiles::default();
    let p = StreamProfile {
        name: "Один".into(),
        preset: "wifi".into(),
        extra_flags: vec!["--no-audio".into()],
    };
    data.active_profile = p.name.clone();
    data.profiles.push(p.clone());
    store.store(data.clone()).unwrap();
    store.store(data.clone()).unwrap();
    assert!(root.join("profiles.json.bak").exists());
    assert_eq!(Store::open(root.clone()).data.active(), 3);
    let path = root.join("profiles.json");
    fs::write(&path, "{").unwrap();
    assert!(store.store(data.clone()).is_err());
    store.reload();
    assert!(store.store(data.clone()).is_err());
    assert_eq!(fs::read_to_string(path).unwrap(), "{");
    data.version = 2;
    assert!(data.validate().is_err());
    data.version = 1;
    data.profiles.push(StreamProfile {
        name: "один".into(),
        ..p
    });
    assert!(data.validate().is_err())
}
#[test]
fn one_row() {
    let mut list = devices(BOTH);
    resolve(
        &mut list,
        &services("pixel _adb-tls-connect._tcp. 192.168.1.24:37821"),
    );
    assert_eq!(visible(&list, "").len(), 1);
    assert_eq!(visible(&list, "")[0].serial, IP);
    assert_eq!(visible(&list, MDNS)[0].serial, MDNS);
    list[0].state = "offline".into();
    assert_eq!(visible(&list, IP)[0].serial, MDNS)
}
fn proof(id: &str) -> usize {
    let mut list = devices(BOTH);
    resolve_ids(&mut list, &[(0, "PHONE001".into()), (1, id.into())]);
    visible(&list, "").len()
}
#[test]
fn same() {
    assert_eq!(proof("PHONE001"), 1)
}
#[test]
fn different() {
    assert_eq!(proof("PHONE002"), 2)
}
#[test]
fn unknown() {
    assert_eq!(proof("unknown"), 2)
}
#[test]
fn never_model_or_pairing() {
    let mut d = devices(&format!("{BOTH}\nPHONE001 device model:Pixel_9_Pro"));
    resolve(
        &mut d,
        &services(
            "pixel _adb-tls-pairing._tcp. 192.168.1.24:37821\npixel _adb-tls-connect._tcp. 192.168.1.24:34567",
        ),
    );
    assert_eq!(visible(&d, "").len(), 3)
}
#[test]
fn reuse() {
    let list = devices(BOTH);
    let mdns = services("pixel _adb-tls-connect._tcp. 192.168.1.24:37821");
    assert_eq!(matching(&list[1..], IP, &mdns).unwrap(), MDNS);
    assert_eq!(matching(&list, IP, &mdns).unwrap(), IP)
}
#[test]
fn stale() {
    let list = devices(BOTH);
    let mut target = list[0].clone();
    target.transport = Some("9".into());
    assert!(check_disconnect(&target, &list).is_err());
    target.serial = "usb".into();
    assert!(check_disconnect(&target, &list).is_err());
    target.serial.clear();
    assert!(check_disconnect(&target, &list).is_err())
}
async fn disconnect(i: usize) {
    let tmp = tempfile::tempdir().unwrap();
    let mut t = fake();
    let adb = tmp.path().join("adb.exe");
    fs::copy(&t.adb, &adb).unwrap();
    t.adb = adb;
    let list = t.connections().await.unwrap();
    t.disconnect(&list[i]).await.unwrap();
    let rest = t.list().await.unwrap();
    assert_eq!(rest.len(), 1);
    assert_ne!(rest[0].serial, list[i].serial)
}
#[tokio::test]
async fn disconnect_ip() {
    disconnect(0).await
}
#[tokio::test]
async fn disconnect_mdns() {
    disconnect(1).await
}
#[tokio::test]
async fn channels() {
    let t = fake();
    let args = [
        "echo",
        "имя с пробелом",
        "abc\"d",
        r"C:\путь с пробелом\",
        "$(not-a-command)&",
    ];
    assert_eq!(t.adb(&args).await.unwrap(), args[1..].join("|"));
    assert_eq!(t.adb(&["noise"]).await.unwrap().len(), 600001);
    assert_eq!(
        run(&t.adb, &["input"], None, Some("001234"), 5)
            .await
            .unwrap(),
        "6"
    )
}
#[tokio::test]
async fn cancel_timeout() {
    let t = fake();
    assert!(run(&t.adb, &["block"], None, None, 1).await.is_err());
    assert!(
        tokio::time::timeout(
            Duration::from_millis(150),
            run(&t.adb, &["block"], None, None, 0)
        )
        .await
        .is_err()
    )
}
#[tokio::test]
async fn pair_apps() {
    let t = fake();
    assert_eq!(
        t.pair("192.168.1.24:41259", "001234")
            .await
            .unwrap()
            .unwrap(),
        IP
    );
    assert!(t.pair(IP, "111111").await.is_err());
    assert_eq!(t.apps(IP).await.unwrap().len(), 3)
}
#[tokio::test]
async fn monitor() {
    let server = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
    let port = server.local_addr().unwrap().port();
    let peer = tokio::spawn(async move {
        let (mut conn, _) = server.accept().await.unwrap();
        let mut command = [0; 22];
        conn.read_exact(&mut command).await.unwrap();
        assert_eq!(&command, b"0012host:track-devices");
        conn.write_all(b"OKAY0009a\tdevice\n0000").await.unwrap()
    });
    let mut count = 0;
    assert!(track(port, || count += 1).await.is_err());
    peer.await.unwrap();
    assert_eq!(count, 2)
}
#[tokio::test]
async fn transfer() {
    let t = fake();
    let tmp = tempfile::tempdir().unwrap();
    let dir = tmp.path().to_str().unwrap();
    let stop = CancellationToken::new();
    let target = t.receive(IP, "пример.txt", dir, &stop).await.unwrap();
    assert_eq!(fs::read_to_string(&target).unwrap(), "test");
    fs::write(&target, "original").unwrap();
    assert!(t.receive(IP, "пример.txt", dir, &stop).await.is_err());
    assert_eq!(fs::read_to_string(&target).unwrap(), "original");
    assert_eq!(
        t.send(IP, &target, "", &stop).await.unwrap(),
        "/sdcard/Download/пример.txt"
    );
    let existing = tmp.path().join("existing.txt");
    fs::write(&existing, "a").unwrap();
    assert!(
        t.send(IP, existing.to_str().unwrap(), "", &stop)
            .await
            .is_err()
    )
}
#[tokio::test]
async fn cancelled_download() {
    let t = fake();
    let tmp = tempfile::tempdir().unwrap();
    let stop = CancellationToken::new();
    let cancel = stop.clone();
    tokio::spawn(async move {
        tokio::time::sleep(Duration::from_millis(300)).await;
        cancel.cancel()
    });
    assert!(
        t.receive(IP, "slow", tmp.path().to_str().unwrap(), &stop)
            .await
            .is_err()
    );
    assert_eq!(tmp.path().read_dir().unwrap().count(), 0)
}
#[tokio::test]
async fn diagnostic() {
    let tmp = tempfile::tempdir().unwrap();
    let t = fake();
    let stop = CancellationToken::new();
    let cancel = stop.clone();
    t.capture(IP, tmp.path(), &stop, move || {
        tokio::spawn(async move {
            tokio::time::sleep(Duration::from_millis(500)).await;
            cancel.cancel();
        });
    })
    .await
    .unwrap();
    let dir = tmp.path().join("diagnostics").join(&history(tmp.path())[0]);
    assert_eq!(fs::read_dir(&dir).unwrap().count(), 4);
    let log = dir.join(FILES[0]);
    assert!(analyze(&log).unwrap().contains("UnknownHostException"));
    fs::write(&log, "EAI_AGAIN\n".repeat(25)).unwrap();
    let text = analyze(&log).unwrap();
    assert_eq!(text.lines().count(), 13);
    assert!(text.lines().nth(1).unwrap().starts_with("14 "))
}
#[tokio::test]
async fn sessions() {
    let t = fake();
    let (a, mut first) = t.start(1, request(), &[]).await.unwrap();
    assert!(!a.args.contains(&"--no-audio".into()));
    let mut r = request();
    r.display = Some("--new-display".into());
    let (b, second) = t.start(2, r, &[a]).await.unwrap();
    assert!(b.args.contains(&"--no-audio".into()));
    let (tx, rx) = tokio::sync::mpsc::unbounded_channel();
    tx.send("force").unwrap();
    scrcpy::watch(second, rx, || {}).await.unwrap();
    assert!(first.try_wait().unwrap().is_none());
    first.kill().await.unwrap()
}
