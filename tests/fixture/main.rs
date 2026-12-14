use std::{
    env, fs,
    io::{self, Write},
    thread::sleep,
    time::Duration,
};
fn main() {
    let args: Vec<_> = env::args().skip(1).collect();
    let input = || {
        let mut buf = String::new();
        io::stdin().read_line(&mut buf).unwrap();
        buf.trim_end().to_string()
    };
    let dir = env::current_exe().unwrap().parent().unwrap().to_owned();
    let delay = || sleep(Duration::from_secs(60));
    let ip = "192.168.1.24:37821";
    let mdns = "pixel._adb-tls-connect._tcp";
    match args[0].as_str() {
        "version" => println!("Android Debug Bridge\nVersion 37 (test)"),
        "--version" => println!("scrcpy 4.1 (test)"),
        "--help" => println!("--new-display --start-app --list-apps --keep-active"),
        "echo" => print!("{}", args[1..].join("|")),
        "noise" => {
            print!("{}", "x".repeat(300000));
            eprint!("{}", "y".repeat(300000))
        }
        "input" => print!("{}", input().len()),
        "block" => delay(),
        "devices" => {
            println!("List of devices attached");
            if env::var_os("AL_EMPTY").is_none() {
                let removed = fs::read_to_string(dir.join("removed")).unwrap_or_default();
                for (i, id) in [ip, mdns].iter().enumerate() {
                    if removed != *id {
                        println!("{id} device model:Pixel_9_Pro transport_id:{}", i + 1)
                    }
                }
            }
        }
        "mdns" => println!(
            "pixel _adb-tls-connect._tcp. {ip}\npixel _adb-tls-pairing._tcp. 192.168.1.24:41259"
        ),
        "disconnect" => fs::write(dir.join("removed"), &args[1]).unwrap(),
        "connect" => std::process::exit(2),
        "pair" => {
            if args.len() != 2 || input() != "001234" {
                std::process::exit(1)
            }
            println!("Successfully paired [guid=pixel]")
        }
        "-s" => match args[2].as_str() {
            "logcat" => {
                println!("D FOTA: UnknownHostException");
                io::stdout().flush().unwrap();
                delay()
            }
            "pull" => {
                fs::write(args.last().unwrap(), "test").unwrap();
                if args[3].ends_with("slow") {
                    delay()
                }
            }
            "shell" if args.last().unwrap().contains("existing.txt") => std::process::exit(1),
            _ => println!("test network"),
        },
        _ if args.iter().any(|s| s == "--list-apps") => {
            println!("[server] INFO: List of apps:");
            for name in ["Chrome", "Telegram", "Настройки"] {
                println!(" - {name:30} org.test.app{}", name.len())
            }
        }
        _ => delay(),
    }
}
