use crate::process::{Tools, run};
use anyhow::{Result, bail, ensure};
use std::path::Path;
use tokio_util::sync::CancellationToken;

const DOWNLOAD: &str = "/sdcard/Download";
pub fn quote(s: &str) -> String {
    format!("'{}'", s.replace('\'', "'\\''"))
}
pub fn name(path: &str) -> Result<&str> {
    let name = path.rsplit('/').next().unwrap_or("");
    let bad = regex::Regex::new(
        r"(?i)^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³]|CONIN\$|CONOUT\$) *(\.|$)",
    )
    .unwrap();
    ensure!(
        !name.is_empty()
            && !path.contains('\0')
            && !name.ends_with(['.', ' '])
            && !name
                .chars()
                .any(|c| c.is_control() || r#"<>:"\|?*"#.contains(c))
            && !bad.is_match(name),
        "Недопустимое имя файла Windows"
    );
    Ok(name)
}
impl Tools {
    async fn shell(&self, s: &str, cmd: &str) -> Result<()> {
        self.adb(&["-s", s, "shell", "-T", cmd]).await?;
        Ok(())
    }
    pub async fn send(
        &self,
        s: &str,
        local: &str,
        remote: &str,
        stop: &CancellationToken,
    ) -> Result<String> {
        let file = Path::new(local);
        ensure!(
            file.is_file() && file.is_absolute(),
            "Выберите файл на компьютере"
        );
        let name = file.file_name().unwrap().to_string_lossy();
        let dir = if remote.is_empty() { DOWNLOAD } else { remote };
        ensure!(
            dir.starts_with('/') && !dir.contains('\0'),
            "Нужен полный путь к папке Android"
        );
        let dir = format!("{}/", dir.trim_end_matches('/'));
        let dst = format!("{dir}{name}");
        let temp = format!(
            "{dir}.android-link-{}-{}",
            std::process::id(),
            time::OffsetDateTime::now_utc().unix_timestamp_nanos()
        );
        let tmp = format!("{temp}/{name}");
        let (d, f, t, p) = (quote(&dir), quote(&dst), quote(&temp), quote(&tmp));
        let init = if dir == format!("{DOWNLOAD}/") {
            "mkdir -p"
        } else {
            "test -d"
        };
        self.ensure(s).await?;
        ensure!(!stop.is_cancelled(), "Отменено");
        self.shell(
            s,
            &format!("{init} {d} && test ! -e {f} && test ! -L {f} && mkdir {t}"),
        )
        .await
        .map_err(|_| anyhow::anyhow!("Проверьте папку и убедитесь, что имя свободно"))?;
        let result = async {
            let args = ["-s", s, "push", local, &tmp];
            tokio::select! {
                _ = stop.cancelled() => bail!("Передача отменена"),
                res = run(&self.adb, &args, None, None, 0) => res?
            };
            ensure!(!stop.is_cancelled(), "Передача отменена");
            let commit =
                format!("test ! -e {f} && test ! -L {f} && mv -n {p} {d} && test ! -e {p}");
            self.shell(s, &commit).await?;
            Ok(dst)
        }
        .await;
        if self
            .shell(s, &format!("rm -f {p} && rmdir {t}"))
            .await
            .is_err()
        {
            bail!("Проверьте результат передачи. Осталась временная папка {temp}")
        }
        result
    }
    pub async fn receive(
        &self,
        s: &str,
        remote: &str,
        folder: &str,
        stop: &CancellationToken,
    ) -> Result<String> {
        let path = if remote.starts_with('/') {
            remote.to_string()
        } else {
            format!("{DOWNLOAD}/{remote}")
        };
        let dir = Path::new(folder);
        ensure!(
            dir.is_absolute() && dir.is_dir(),
            "Выберите папку на компьютере"
        );
        let target = dir.join(name(&path)?);
        ensure!(
            !target.try_exists()? && !target.is_symlink(),
            "Имя занято. Выберите другую папку"
        );
        self.ensure(s).await?;
        self.shell(s, &format!("test -f {}", quote(&path))).await?;
        let tmp = tempfile::Builder::new()
            .prefix(".android-link-")
            .suffix(".part")
            .tempfile_in(dir)?
            .into_temp_path();
        let local = tmp.to_string_lossy();
        let args = ["-s", s, "pull", path.as_str(), &local];
        tokio::select! {_ = stop.cancelled()=>bail!("Передача отменена"),res=run(&self.adb,&args,None,None,0)=>res?};
        ensure!(!stop.is_cancelled(), "Передача отменена");
        tmp.persist_noclobber(&target)?;
        Ok(target.display().to_string())
    }
}
