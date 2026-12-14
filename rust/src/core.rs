use anyhow::{Result, bail, ensure};
use regex::Regex;
use serde::{Deserialize, Serialize};
use std::{collections::HashSet, sync::LazyLock};

pub const PRESETS: [&str; 3] = ["original", "wifi", "light"];
pub const NAMES: [&str; 3] = ["Исходный", "Для Wi-Fi", "Лёгкий"];
pub const QUALITY: [&str; 3] = [
    "H.265  ·  16 Мбит/с",
    "H.264  ·  8 Мбит/с  ·  1080p  ·  60 FPS",
    "H.264  ·  4 Мбит/с  ·  720p  ·  30 FPS",
];

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct StreamProfile {
    #[serde(alias = "name")]
    pub name: String,
    #[serde(alias = "preset")]
    pub preset: String,
    #[serde(alias = "extraFlags")]
    pub extra_flags: Vec<String>,
}
#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct Profiles {
    #[serde(alias = "version")]
    pub version: u32,
    #[serde(alias = "activeProfile")]
    pub active_profile: String,
    #[serde(alias = "profiles")]
    pub profiles: Vec<StreamProfile>,
}
impl Default for Profiles {
    fn default() -> Self {
        Self {
            version: 1,
            active_profile: NAMES[0].into(),
            profiles: vec![],
        }
    }
}
impl Profiles {
    pub fn all(&self) -> Vec<StreamProfile> {
        PRESETS
            .iter()
            .enumerate()
            .map(|(i, k)| StreamProfile {
                name: NAMES[i].into(),
                preset: k.to_string(),
                extra_flags: vec![],
            })
            .chain(self.profiles.clone())
            .collect()
    }
    pub fn active(&self) -> usize {
        self.all()
            .iter()
            .position(|p| p.name.to_lowercase() == self.active_profile.to_lowercase())
            .unwrap_or(0)
    }
    pub fn validate(&self) -> Result<()> {
        ensure!(self.version == 1, "Неизвестная версия profiles.json");
        let mut seen = HashSet::new();
        for p in self.all() {
            ensure!(
                !p.name.trim().is_empty()
                    && !p.name.chars().any(char::is_control)
                    && seen.insert(p.name.to_lowercase()),
                "Введите уникальное имя профиля"
            );
            ensure!(
                PRESETS.contains(&p.preset.to_ascii_lowercase().as_str()),
                "Неизвестный пресет"
            );
            ensure!(
                p.extra_flags
                    .iter()
                    .filter(|a| a.starts_with("--new-display="))
                    .count()
                    <= 1,
                "Повтор размера дисплея"
            );
            for f in &p.extra_flags {
                validate_flag(f)?;
            }
        }
        Ok(())
    }
}
impl StreamProfile {
    pub fn index(&self) -> usize {
        PRESETS
            .iter()
            .position(|x| x.eq_ignore_ascii_case(&self.preset))
            .unwrap_or(0)
    }
    pub fn flag(&self, f: &str) -> bool {
        self.extra_flags.iter().any(|a| a == f)
    }
    pub fn size(&self) -> (&str, &str) {
        let value = self
            .extra_flags
            .iter()
            .find_map(|s| s.strip_prefix("--new-display="))
            .unwrap_or_default();
        value.split_once('/').unwrap_or((value, ""))
    }
}
pub fn validate_flag(s: &str) -> Result<()> {
    static FLAG: LazyLock<Regex> =
        LazyLock::new(|| Regex::new(r"^--([a-z][a-z0-9-]*)(?:=[^\r\n\x00]*)?\z").unwrap());
    static SIZE: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r"^--new-display=(?:[1-9][0-9]{0,4}x[1-9][0-9]{0,4}(?:/[1-9][0-9]{0,4})?|/[1-9][0-9]{0,4})\z").unwrap()
    });
    if SIZE.is_match(s) {
        return Ok(());
    }
    let Some(m) = FLAG.captures(s) else {
        bail!("Нужен один параметр --флаг или --флаг=значение на строку")
    };
    let reserved = "serial select-usb select-tcpip tcpip display-id new-display start-app otg list-apps list-displays list-encoders list-cameras list-camera-sizes list-camera-fps help version kill-adb-on-close video-source pause-on-exit";
    ensure!(
        !reserved.split_whitespace().any(|r| r.starts_with(&m[1])),
        "Параметр --{} занят лаунчером. Проверьте размер дисплея.",
        &m[1]
    );
    Ok(())
}
pub fn display(size: &str, dpi: &str) -> Result<String> {
    let size = size
        .trim()
        .to_lowercase()
        .replace(['х', '×'], "x")
        .split('x')
        .map(str::trim)
        .collect::<Vec<_>>()
        .join("x");
    let dpi = dpi.trim();
    if size.is_empty() && dpi.is_empty() {
        return Ok("--new-display".into());
    }
    let s = format!(
        "--new-display={size}{}{dpi}",
        if dpi.is_empty() { "" } else { "/" }
    );
    validate_flag(&s)?;
    Ok(s)
}
#[derive(Clone)]
pub struct LaunchRequest {
    pub serial: String,
    pub profile: StreamProfile,
    pub display: Option<String>,
    pub package: Option<String>,
    pub audio: Option<bool>,
    pub awake: Option<bool>,
}
static PACKAGE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"^[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*\z").unwrap()
});
impl LaunchRequest {
    pub fn args(&self) -> Result<Vec<String>> {
        let mut args = vec![
            format!("--serial={}", self.serial),
            "--pause-on-exit=false".into(),
        ];
        let base = match self.profile.index() {
            0 => "--video-codec=h265 --video-bit-rate=16M",
            1 => "--video-codec=h264 --video-bit-rate=8M --max-size=1080 --max-fps=60",
            _ => "--video-codec=h264 --video-bit-rate=4M --max-size=720 --max-fps=30",
        };
        args.extend(base.split_whitespace().map(String::from));
        let mut screen = "--new-display";
        for f in &self.profile.extra_flags {
            validate_flag(f)?;
            if f.starts_with("--new-display=") {
                screen = f;
                continue;
            }
            if f == "--keep-active"
                || (self.audio.is_some() && f == "--no-audio")
                || (self.audio == Some(false)
                    && (f.starts_with("--audio-") || f == "--require-audio"))
            {
                continue;
            }
            args.push(f.clone())
        }
        if self.audio == Some(false) {
            args.push("--no-audio".into())
        }
        if self
            .awake
            .unwrap_or_else(|| self.profile.flag("--keep-active"))
        {
            args.push("--keep-active".into())
        }
        if self.display.is_some() || self.package.is_some() {
            if let Some(custom) = self.display.as_deref().filter(|d| *d != "--new-display") {
                ensure!(custom.starts_with("--new-display="), "Неверный дисплей");
                validate_flag(custom)?;
                screen = custom
            }
            args.push(screen.into())
        }
        if let Some(pkg) = &self.package {
            ensure!(PACKAGE.is_match(pkg), "Неверное имя пакета");
            args.push(format!("--start-app={pkg}"))
        }
        Ok(args)
    }
}
#[derive(Clone, Debug, Ord, PartialOrd, Eq, PartialEq)]
pub struct AndroidApp {
    pub name: String,
    pub package: String,
}
pub fn parse_apps(text: &str) -> Vec<AndroidApp> {
    let ansi = Regex::new(r"\x1b\[[0-?]*[ -/]*[@-~]").unwrap();
    let clean = ansi.replace_all(text, "");
    let mut out = vec![];
    let mut pending = None;
    for line in clean
        .lines()
        .skip_while(|l| !l.trim_end().ends_with("List of apps:"))
        .skip(1)
    {
        if let Some(rest) = line
            .strip_prefix(" - ")
            .or_else(|| line.strip_prefix(" * "))
        {
            if let Some((name, pkg)) = rest.trim_end().rsplit_once(' ')
                && name.encode_utf16().count() >= 30
                && PACKAGE.is_match(pkg)
            {
                out.push(AndroidApp {
                    name: name.trim().into(),
                    package: pkg.into(),
                });
                pending = None;
            } else {
                pending = Some(rest.trim().to_string())
            }
        } else if let Some(name) = pending.take()
            && line.starts_with(&" ".repeat(34))
            && PACKAGE.is_match(line.trim())
        {
            out.push(AndroidApp {
                name,
                package: line.trim().into(),
            })
        }
    }
    out.sort();
    out.dedup();
    out
}
