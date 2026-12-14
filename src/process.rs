use anyhow::{Context, Result, bail, ensure};
use std::{
    env,
    path::{Path, PathBuf},
    process::Stdio,
    time::Duration,
};
use tokio::{
    io::{AsyncRead, AsyncReadExt, AsyncWriteExt},
    process::{Child, Command},
    time::timeout,
};

pub fn spawn(path: &Path, args: &[&str], adb: Option<&Path>, input: bool) -> Result<Child> {
    ensure!(
        !path.as_os_str().is_empty(),
        "Укажите путь к инструменту в настройках"
    );
    let mut c = Command::new(path);
    c.args(args)
        .creation_flags(0x08000000)
        .kill_on_drop(true)
        .stdin(if input { Stdio::piped() } else { Stdio::null() })
        .stdout(Stdio::piped())
        .stderr(Stdio::piped());
    if let Some(p) = adb.filter(|p| !p.as_os_str().is_empty()) {
        c.env("ADB", p);
    }
    c.spawn()
        .with_context(|| format!("Не удалось открыть {}", path.display()))
}
pub async fn tail(mut stream: impl AsyncRead + Unpin, max: usize) -> String {
    let mut buf = [0; 8192];
    let mut data = vec![];
    while let Ok(n) = stream.read(&mut buf).await {
        if n == 0 {
            break;
        }
        data.extend_from_slice(&buf[..n]);
        if data.len() > max {
            data.drain(..data.len() - max);
        }
    }
    String::from_utf8_lossy(&data).into_owned()
}
pub async fn run(
    path: &Path,
    args: &[&str],
    adb: Option<&Path>,
    input: Option<&str>,
    secs: u64,
) -> Result<String> {
    let mut c = spawn(path, args, adb, input.is_some())?;
    let out = c.stdout.take().unwrap();
    let err = c.stderr.take().unwrap();
    let job = async move {
        if let Some(pin) = input {
            let mut pipe = c.stdin.take().unwrap();
            pipe.write_all(format!("{pin}\n").as_bytes()).await?;
        }
        let (status, out, err) = tokio::join!(c.wait(), tail(out, 4_000_000), tail(err, 4_000_000));
        let result = format!("{out}\n{err}");
        if !status?.success() {
            if input.is_some() {
                bail!("Сопряжение отклонено")
            }
            bail!(
                "Ошибка команды. {}",
                result.trim().chars().take(1300).collect::<String>()
            )
        }
        Ok(result.trim_end().to_string())
    };
    if secs == 0 {
        job.await
    } else {
        timeout(Duration::from_secs(secs), job)
            .await
            .context("Истекло время ожидания команды")?
    }
}
#[derive(Default, Clone, Debug)]
pub struct Tools {
    pub adb: PathBuf,
    pub scrcpy: PathBuf,
    pub a_version: String,
    pub s_version: String,
    pub help: String,
}
fn find(name: &str, configured: &str, dirs: &[PathBuf]) -> PathBuf {
    if !configured.trim().is_empty() {
        let p = PathBuf::from(configured.trim().trim_matches('"'));
        let p = if p.is_dir() { p.join(name) } else { p };
        if p.is_absolute()
            && p.is_file()
            && p.file_name().is_some_and(|s| s.eq_ignore_ascii_case(name))
        {
            return p;
        }
        return PathBuf::new();
    }
    dirs.iter()
        .map(|d| d.join(name))
        .find(|p| p.is_file())
        .unwrap_or_default()
}
impl Tools {
    pub async fn discover(adb: &str, scrcpy: &str) -> Self {
        let mut dirs: Vec<_> = env::split_paths(&env::var_os("PATH").unwrap_or_default())
            .filter(|p| p.is_absolute() && !p.to_string_lossy().starts_with(r"\\"))
            .collect();
        let local = PathBuf::from(env::var_os("LOCALAPPDATA").unwrap_or_default());
        for pkg in std::fs::read_dir(local.join("Microsoft/WinGet/Packages"))
            .into_iter()
            .flatten()
            .flatten()
        {
            if pkg
                .file_name()
                .to_string_lossy()
                .starts_with("Genymobile.scrcpy")
            {
                let mut siblings = std::fs::read_dir(pkg.path())
                    .into_iter()
                    .flatten()
                    .flatten()
                    .map(|d| d.path())
                    .filter(|d| {
                        d.file_name()
                            .unwrap()
                            .to_string_lossy()
                            .starts_with("scrcpy-win")
                    })
                    .collect::<Vec<_>>();
                siblings.sort();
                dirs.extend(siblings.into_iter().rev())
            }
        }
        dirs.push(local.join("Android/Sdk/platform-tools"));
        let mut s = find("scrcpy.exe", scrcpy, &dirs);
        if let Some(dir) = s.parent() {
            dirs.insert(0, dir.to_owned())
        }
        let mut a = find("adb.exe", adb, &dirs);
        let a_version = match run(&a, &["version"], None, None, 8).await {
            Ok(t) => t.lines().take(2).last().unwrap_or_default().to_string(),
            Err(_) => {
                a.clear();
                "ADB не найден".into()
            }
        };
        let mut help = String::new();
        let s_version = match run(&s, &["--version"], Some(&a), None, 8).await {
            Ok(t) => {
                help = run(&s, &["--help"], Some(&a), None, 8)
                    .await
                    .unwrap_or_default();
                t.lines().next().unwrap_or_default().to_string()
            }
            Err(_) => {
                s.clear();
                "scrcpy не найден".into()
            }
        };
        Self {
            adb: a,
            scrcpy: s,
            a_version,
            s_version,
            help,
        }
    }
    pub async fn adb(&self, args: &[&str]) -> Result<String> {
        run(&self.adb, args, None, None, 8).await
    }
}
