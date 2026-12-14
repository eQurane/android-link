use crate::{core::Profiles, platform};
use anyhow::{Result, ensure};
use serde::{Deserialize, Serialize};
use std::{
    fs,
    io::{ErrorKind, Write},
    path::{Path, PathBuf},
};
use time::{OffsetDateTime, macros::format_description};
#[derive(Clone, Default, Serialize, Deserialize)]
#[serde(default)]
pub struct Settings {
    pub theme: i32,
    pub adb: String,
    pub scrcpy: String,
    pub width: u32,
    pub height: u32,
}
pub fn now() -> OffsetDateTime {
    OffsetDateTime::now_local().unwrap_or_else(|_| OffsetDateTime::now_utc())
}
pub fn stamp() -> String {
    now()
        .format(format_description!(
            "[year]-[month]-[day]_[hour]-[minute]-[second]-[subsecond digits:3]"
        ))
        .unwrap()
}
pub fn log(root: &Path, message: &str) {
    let dir = root.join("logs");
    let _ = fs::create_dir_all(&dir);
    let file = dir.join(format!("android-link-{}.log", &stamp()[..10]));
    let re = regex::Regex::new(r"\b\d{6}\b|(?:\d{1,3}\.){3}\d{1,3}|[a-zA-Z]:\\[^\r\n]+").unwrap();
    if file.metadata().is_ok_and(|m| m.len() > 2_000_000) {
        return;
    }
    if let Ok(mut out) = fs::OpenOptions::new().append(true).create(true).open(file) {
        let _ = writeln!(
            out,
            "{} {}",
            stamp(),
            re.replace_all(message, "…")
                .chars()
                .take(500)
                .collect::<String>()
        );
    }
    for entry in fs::read_dir(dir).into_iter().flatten().flatten() {
        let name = entry.file_name();
        let s = name.to_string_lossy();
        if s.starts_with("android-link-")
            && s.ends_with(".log")
            && entry
                .metadata()
                .and_then(|m| m.modified())
                .is_ok_and(|t| t.elapsed().is_ok_and(|d| d.as_secs() > 14 * 86400))
        {
            let _ = fs::remove_file(entry.path());
        }
    }
}
fn read(path: &Path) -> Result<Option<Vec<u8>>> {
    match fs::read(path) {
        Ok(bytes) => Ok(Some(bytes)),
        Err(e) if e.kind() == ErrorKind::NotFound => Ok(None),
        Err(e) => Err(e.into()),
    }
}
fn save(path: &Path, value: &impl Serialize, existing: bool) -> Result<Vec<u8>> {
    let dir = path.parent().unwrap();
    fs::create_dir_all(dir)?;
    let bytes = serde_json::to_vec_pretty(value)?;
    let mut tmp = tempfile::NamedTempFile::new_in(dir)?;
    tmp.write_all(&bytes)?;
    tmp.as_file().sync_all()?;
    let tmp = tmp.into_temp_path();
    if existing {
        platform::replace(path, &tmp, &path.with_extension("json.bak"))?
    } else {
        tmp.persist_noclobber(path)?;
    }
    Ok(bytes)
}
pub struct Store {
    pub root: PathBuf,
    pub data: Profiles,
    pub prefs: Settings,
    snapshot: Option<Vec<u8>>,
    pub warning: String,
}
impl Store {
    pub fn open(root: PathBuf) -> Self {
        let prefs = fs::read(root.join("settings.json"))
            .ok()
            .and_then(|b| serde_json::from_slice(&b).ok())
            .unwrap_or_default();
        let mut store = Self {
            root,
            prefs,
            data: Profiles::default(),
            snapshot: None,
            warning: String::new(),
        };
        store.reload();
        store
    }
    fn path(&self) -> PathBuf {
        self.root.join("profiles.json")
    }
    pub fn reload(&mut self) {
        self.warning.clear();
        let result = (|| -> Result<Profiles> {
            self.snapshot = read(&self.path())?;
            let Some(b) = &self.snapshot else {
                return Ok(Profiles::default());
            };
            let data: Profiles =
                serde_json::from_slice(b.strip_prefix(&[0xef, 0xbb, 0xbf]).unwrap_or(b))?;
            data.validate()?;
            Ok(data)
        })();
        self.data = result.unwrap_or_else(|e| {
            self.warning = format!("Профили только в памяти. {e}");
            Profiles::default()
        })
    }
    pub fn store(&mut self, data: Profiles) -> Result<()> {
        data.validate()?;
        self.data = data;
        ensure!(self.warning.is_empty(), "{}", self.warning);
        let path = self.path();
        ensure!(
            read(&path)? == self.snapshot,
            "Файл изменён. Перечитайте профили или экспортируйте изменения."
        );
        self.snapshot = Some(save(&path, &self.data, self.snapshot.is_some())?);
        Ok(())
    }
    pub fn export(&self) -> Result<PathBuf> {
        let p = self.root.join(format!("profiles-{}.json", stamp()));
        save(&p, &self.data, false)?;
        Ok(p)
    }
    pub fn settings(&self) -> Result<()> {
        let path = self.root.join("settings.json");
        save(&path, &self.prefs, path.exists())?;
        Ok(())
    }
}
