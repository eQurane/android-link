use crate::{
    process::{Tools, spawn},
    storage::stamp,
};
use anyhow::Result;
use std::{
    collections::VecDeque,
    fs::{self, File},
    io::{BufRead, BufReader, Read, Seek, SeekFrom},
    path::{Path, PathBuf},
};
use tokio::{
    io::{AsyncRead, AsyncReadExt, AsyncWriteExt},
    time::{Duration, timeout},
};
use tokio_util::sync::CancellationToken;
pub const FILES: [&str; 4] = [
    "logcat.txt",
    "connectivity-before.txt",
    "connectivity-after.txt",
    "logcat-errors.txt",
];
pub fn history(root: &Path) -> Vec<String> {
    let mut dirs: Vec<_> = fs::read_dir(root.join("diagnostics"))
        .into_iter()
        .flatten()
        .flatten()
        .filter(|d| d.path().is_dir())
        .map(|d| d.file_name().to_string_lossy().into_owned())
        .collect();
    dirs.sort_unstable();
    dirs.reverse();
    dirs
}
pub fn preview(path: &Path) -> Result<String> {
    let mut f = File::open(path)?;
    let tail = f.metadata()?.len() > 64000;
    if tail {
        f.seek(SeekFrom::End(-64000))?;
    }
    let mut bytes = vec![];
    f.take(64000).read_to_end(&mut bytes)?;
    Ok(format!(
        "{}{}",
        if tail {
            "Показан конец файла\n"
        } else {
            ""
        },
        String::from_utf8_lossy(&bytes)
    ))
}
pub fn analyze(path: &Path) -> Result<String> {
    let re = regex::Regex::new(
        "(?i)fota|wssyncmldm|omadm|UnknownHostException|SSLHandshakeException|SSLPeerUnverifiedException|SocketTimeoutException|ConnectException|EAI_(AGAIN|NONAME)|ERR_(NAME_NOT_RESOLVED|CONNECTION_[A-Z_]+|SSL_[A-Z_]+|TIMED_OUT)",
    )?;
    let mut matches = VecDeque::new();
    for (i, line) in BufReader::new(File::open(path)?).split(b'\n').enumerate() {
        let bytes = line?;
        let s = String::from_utf8_lossy(&bytes);
        if re.is_match(&s) {
            if matches.len() == 12 {
                matches.pop_front();
            }
            matches.push_back(format!(
                "{}  {}",
                i + 1,
                s.chars().take(600).collect::<String>()
            ))
        }
    }
    Ok(if matches.is_empty() {
        "По ключевым словам совпадений нет.".into()
    } else {
        format!(
            "Возможные сетевые ошибки и события обновления\n{}",
            matches.into_iter().collect::<Vec<_>>().join("\n")
        )
    })
}
async fn copy(mut src: impl AsyncRead + Unpin, path: PathBuf, limit: usize) -> Result<bool> {
    let mut file = tokio::fs::File::create_new(path).await?;
    let mut buf = vec![0; 65536];
    let mut left = limit;
    while left > 0 {
        let n = src.read(&mut buf[..left.min(65536)]).await?;
        if n == 0 {
            break;
        }
        file.write_all(&buf[..n]).await?;
        left -= n
    }
    file.flush().await?;
    Ok(left == 0)
}
impl Tools {
    async fn snapshot(&self, s: &str, path: PathBuf) -> Result<bool> {
        let r = self
            .adb(&["-s", s, "shell", "dumpsys", "-t", "5", "connectivity"])
            .await;
        let ok = r.as_ref().is_ok_and(|t| !t.is_empty());
        tokio::fs::write(
            path,
            format!(
                "{} | ADB: {s}\n{}",
                stamp(),
                r.unwrap_or_else(|e| e.to_string())
            ),
        )
        .await?;
        Ok(ok)
    }
    pub async fn capture(
        &self,
        s: &str,
        root: &Path,
        stop: &CancellationToken,
        started: impl FnOnce(),
    ) -> Result<String> {
        self.ensure(s).await?;
        let dir = root.join("diagnostics").join(stamp());
        fs::create_dir_all(&dir)?;
        let before = self.snapshot(s, dir.join(FILES[1])).await?;
        let mut child = spawn(
            &self.adb,
            &[
                "-s",
                s,
                "logcat",
                "-b",
                "all",
                "-v",
                "threadtime",
                "-T",
                "1",
            ],
            None,
            false,
        )?;
        let out = copy(
            child.stdout.take().unwrap(),
            dir.join(FILES[0]),
            128 * 1024 * 1024,
        );
        let err = copy(
            child.stderr.take().unwrap(),
            dir.join(FILES[3]),
            4 * 1024 * 1024,
        );
        tokio::pin!(out, err);
        started();
        let done = tokio::select! {
        _ = stop.cancelled()=>None,
        result=&mut out=>Some((true,result)),
        result=&mut err=>Some((false,result)),
        _ = child.wait()=>None,
        };
        let _ = child.kill().await;
        let limit = timeout(Duration::from_secs(3), async {
            match done {
                Some((true, r)) => Ok::<_, anyhow::Error>(r? | err.await?),
                Some((false, r)) => Ok(r? | out.await?),
                None => {
                    let (a, b) = tokio::join!(out, err);
                    Ok(a? | b?)
                }
            }
        })
        .await;
        let after = self.snapshot(s, dir.join(FILES[2])).await?;
        let mut msg = if limit?? {
            "Достигнут лимит размера."
        } else if stop.is_cancelled() {
            "Запись сохранена."
        } else {
            "Запись прервалась. Проверьте ошибки ADB."
        }
        .to_string();
        if !before || !after {
            msg.push_str(" Снимки сети неполные.")
        }
        if dir.join(FILES[0]).metadata()?.len() == 0 {
            msg.push_str(" Журнал пуст.")
        }
        Ok(msg)
    }
}
