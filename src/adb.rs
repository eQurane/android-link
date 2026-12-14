use crate::process::{Tools, run};
use anyhow::{Result, bail, ensure};
use regex::Regex;
use std::{
    net::{Ipv4Addr, Ipv6Addr},
    sync::LazyLock,
    time::Duration,
};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    net::TcpStream,
    time::sleep,
};

pub fn address(s: &str) -> Option<String> {
    let (host, port) = s.rsplit_once(':')?;
    if !port.bytes().all(|b| b.is_ascii_digit()) || port.len() > 5 || port.parse::<u16>().ok()? == 0
    {
        return None;
    }
    if let Some(v) = host.strip_prefix('[').and_then(|v| v.strip_suffix(']')) {
        let (ip, scope) = v.split_once('%').unwrap_or((v, ""));
        if v.contains('%')
            && (scope.is_empty()
                || !scope
                    .bytes()
                    .all(|b| b.is_ascii_alphanumeric() || b"_-".contains(&b)))
        {
            return None;
        }
        Some(format!(
            "{}{}",
            ip.parse::<Ipv6Addr>().ok()?,
            &v[ip.len()..]
        ))
    } else {
        Some(host.parse::<Ipv4Addr>().ok()?.to_string())
    }
}
pub fn instance(serial: &str) -> Option<&str> {
    static RE: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r"(?i)^([^.\s]+)\._adb-tls-connect\._tcp(?:\.local)?\.?$").unwrap()
    });
    Some(RE.captures(serial)?.get(1)?.as_str())
}
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct WirelessService {
    pub id: String,
    pub pair: bool,
    pub endpoint: String,
}
pub fn services(text: &str) -> Vec<WirelessService> {
    let mut out = vec![];
    for line in text.lines() {
        let mut parts = line.split_whitespace();
        if let (Some(id), Some(kind), Some(ep)) = (parts.next(), parts.next(), parts.next()) {
            let pair = match kind.trim_end_matches('.').trim_end_matches(".local") {
                "_adb-tls-pairing._tcp" => true,
                "_adb-tls-connect._tcp" => false,
                _ => continue,
            };
            if address(ep).is_some() {
                let s = WirelessService {
                    id: id.into(),
                    pair,
                    endpoint: ep.into(),
                };
                if !out.contains(&s) {
                    out.push(s)
                }
            }
        }
    }
    out.sort_by(|a, b| a.endpoint.cmp(&b.endpoint));
    out
}
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct AndroidDevice {
    pub serial: String,
    pub state: String,
    pub name: String,
    pub transport: Option<String>,
    pub endpoint: String,
}
impl AndroidDevice {
    pub fn ready(&self) -> bool {
        self.state == "device"
    }
    pub fn wifi(&self) -> bool {
        instance(&self.serial).is_some() || address(&self.serial).is_some()
    }
    pub fn link(&self) -> &str {
        if self.wifi() {
            "Wi-Fi"
        } else if self.serial.starts_with("emulator-") {
            "Эмулятор"
        } else {
            "USB"
        }
    }
    pub fn status(&self) -> &str {
        match self.state.as_str() {
            "device" => "Подключено",
            "offline" => "Нет связи",
            "authorizing" | "unauthorized" => "Подтвердите отладку на телефоне",
            "connecting" => "Подключение…",
            "no permissions" => "Нет разрешения",
            _ => "Недоступно для трансляции",
        }
    }
}
pub fn devices(text: &str) -> Vec<AndroidDevice> {
    static RE: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r"^(\S+)\s+(device|offline|unauthorized|authorizing|connecting|recovery|sideload|bootloader|rescue|no permissions)(?:\s+.*)?$").unwrap()
    });
    text.lines()
        .filter_map(|line| {
            let m = RE.captures(line.trim())?;
            let field = |key: &str| {
                line.split_whitespace()
                    .skip(2)
                    .find_map(|s| s.strip_prefix(key))
            };
            Some(AndroidDevice {
                serial: m[1].into(),
                state: m[2].into(),
                name: field("model:").unwrap_or(&m[1]).replace('_', " "),
                transport: field("transport_id:").map(str::to_string),
                endpoint: m[1].into(),
            })
        })
        .collect()
}
pub fn resolve(list: &mut [AndroidDevice], mdns: &[WirelessService]) {
    for d in list {
        if let Some(id) = instance(&d.serial) {
            let mut candidates = mdns.iter().filter(|s| !s.pair && s.id == id);
            if let Some(s) = candidates.next()
                && candidates.next().is_none()
            {
                d.endpoint = s.endpoint.clone()
            }
        }
    }
}
pub fn resolve_ids(list: &mut [AndroidDevice], ids: &[(usize, String)]) {
    for (i, id) in ids {
        if instance(&list[*i].serial).is_none()
            || id.eq_ignore_ascii_case("unknown")
            || !(4..=64).contains(&id.len())
            || !id
                .bytes()
                .all(|c| c.is_ascii_alphanumeric() || b"_-".contains(&c))
        {
            continue;
        }
        let matches: Vec<_> = ids
            .iter()
            .filter(|(_, v)| v == id)
            .map(|(j, _)| *j)
            .collect();
        if matches.len() == 2
            && let Some(j) = matches
                .iter()
                .find(|j| address(&list[**j].serial).is_some())
        {
            list[*i].endpoint = list[*j].serial.clone()
        }
    }
}
pub fn visible(list: &[AndroidDevice], selected: &str) -> Vec<AndroidDevice> {
    let mut rows: Vec<AndroidDevice> = vec![];
    let rank = |d: &AndroidDevice| (d.ready(), d.serial == selected, d.serial == d.endpoint);
    for d in list {
        if let Some(row) = rows
            .iter_mut()
            .find(|r| r.wifi() == d.wifi() && r.endpoint == d.endpoint)
        {
            if rank(d) > rank(row) {
                *row = d.clone()
            }
        } else {
            rows.push(d.clone())
        }
    }
    rows
}
pub fn select(list: &[AndroidDevice], previous: &str) -> String {
    let ready: Vec<_> = list.iter().filter(|d| d.ready()).collect();
    if ready.len() == 1 {
        ready[0].serial.clone()
    } else if ready.iter().any(|d| d.serial == previous) {
        previous.into()
    } else {
        String::new()
    }
}
pub fn matching(list: &[AndroidDevice], ep: &str, mdns: &[WirelessService]) -> Option<String> {
    let mut resolved = list.to_owned();
    resolve(&mut resolved, mdns);
    let mut found = resolved.iter().filter(|d| d.ready() && d.endpoint == ep);
    if resolved.iter().any(|d| d.ready() && d.serial == ep) {
        return Some(ep.into());
    }
    let d = found.next()?;
    found.next().is_none().then(|| d.serial.clone())
}
pub fn check_disconnect(d: &AndroidDevice, latest: &[AndroidDevice]) -> Result<()> {
    ensure!(
        d.wifi()
            && latest
                .iter()
                .any(|x| x.serial == d.serial && x.transport == d.transport),
        "Подключение уже изменилось. Проверьте список устройств."
    );
    Ok(())
}
impl Tools {
    pub async fn list(&self) -> Result<Vec<AndroidDevice>> {
        Ok(devices(&self.adb(&["devices", "-l"]).await?))
    }
    pub async fn ensure(&self, serial: &str) -> Result<()> {
        ensure!(
            self.list()
                .await?
                .iter()
                .any(|d| d.ready() && d.serial == serial),
            "Телефон отключён или ожидает авторизации"
        );
        Ok(())
    }
    pub async fn services(&self) -> Vec<WirelessService> {
        services(&self.adb(&["mdns", "services"]).await.unwrap_or_default())
    }
    pub async fn connections(&self) -> Result<Vec<AndroidDevice>> {
        let mut list = self.list().await?;
        if list.iter().any(|d| instance(&d.serial).is_some()) {
            resolve(&mut list, &self.services().await)
        }
        let missing = |d: &AndroidDevice| instance(&d.serial).is_some() && d.endpoint == d.serial;
        if list.iter().any(|d| d.ready() && missing(d))
            && list
                .iter()
                .any(|d| d.ready() && address(&d.serial).is_some())
        {
            let mut jobs = tokio::task::JoinSet::new();
            for (i, d) in list
                .iter()
                .enumerate()
                .filter(|(_, d)| d.ready() && (missing(d) || address(&d.serial).is_some()))
            {
                let a = self.adb.clone();
                let serial = d.serial.clone();
                jobs.spawn(async move {
                    (
                        i,
                        run(
                            &a,
                            &["-s", &serial, "shell", "getprop", "ro.serialno"],
                            None,
                            None,
                            2,
                        )
                        .await
                        .unwrap_or_default()
                        .trim()
                        .to_owned(),
                    )
                });
            }
            let mut ids = vec![];
            while let Some(Ok(pair)) = jobs.join_next().await {
                ids.push(pair)
            }
            resolve_ids(&mut list, &ids)
        }
        Ok(list)
    }
    pub async fn connect(&self, ep: &str) -> Result<String> {
        ensure!(address(ep).is_some(), "Введите IP и порт подключения");
        let list = self.list().await?;
        let mut mdns = if list.iter().any(|d| instance(&d.serial).is_some()) {
            self.services().await
        } else {
            vec![]
        };
        if let Some(s) = matching(&list, ep, &mdns) {
            return Ok(s);
        }
        let result = self.adb(&["connect", ep]).await;
        for i in 0..5 {
            if i == 1 {
                mdns = self.services().await
            }
            if let Some(s) = matching(&self.list().await?, ep, &mdns) {
                return Ok(s);
            }
            sleep(Duration::from_millis(350)).await
        }
        bail!("Проверьте порт подключения. {}", result?)
    }
    pub async fn pair(&self, ep: &str, code: &str) -> Result<Option<String>> {
        let host = address(ep).ok_or_else(|| anyhow::anyhow!("Проверьте адрес сопряжения"))?;
        ensure!(
            code.len() == 6 && code.bytes().all(|b| b.is_ascii_digit()),
            "Введите шестизначный код"
        );
        let text = run(&self.adb, &["pair", ep], None, Some(code), 20).await;
        let Ok(text) = text else {
            bail!("Сопряжение не удалось. Запросите новый код.")
        };
        ensure!(
            text.to_lowercase().contains("successfully paired"),
            "Код не принят. Запросите новый код."
        );
        let guid = text
            .split_once("[guid=")
            .and_then(|(_, x)| x.split_once(']'))
            .map(|(id, _)| id);
        for _ in 0..3 {
            let list = visible(&self.connections().await.unwrap_or_default(), "");
            let mut found = list.iter().filter(|d| {
                d.ready()
                    && (address(&d.endpoint).as_ref() == Some(&host)
                        || (guid.is_some() && instance(&d.serial) == guid))
            });
            if let Some(d) = found.next() {
                if found.next().is_none() {
                    return Ok(Some(d.serial.clone()));
                }
            } else {
                let services = self.services().await;
                let mut matches = services
                    .iter()
                    .filter(|s| !s.pair && address(&s.endpoint).as_ref() == Some(&host));
                if let Some(s) = matches.next()
                    && matches.next().is_none()
                {
                    return Ok(self.connect(&s.endpoint).await.ok());
                }
            }
            sleep(Duration::from_millis(600)).await
        }
        Ok(None)
    }
    pub async fn disconnect(&self, d: &AndroidDevice) -> Result<()> {
        check_disconnect(d, &self.list().await?)?;
        self.adb(&["disconnect", &d.serial]).await?;
        for _ in 0..5 {
            if !self.list().await?.iter().any(|x| x.serial == d.serial) {
                return Ok(());
            }
            sleep(Duration::from_millis(200)).await
        }
        bail!("ADB всё ещё видит адрес. Возможно, телефон подключился снова.")
    }
}
pub async fn track(port: u16, mut notify: impl FnMut()) -> Result<()> {
    let mut s = TcpStream::connect((Ipv4Addr::LOCALHOST, port)).await?;
    s.write_all(b"0012host:track-devices").await?;
    let mut header = [0; 4];
    s.read_exact(&mut header).await?;
    ensure!(&header == b"OKAY", "ADB не поддерживает наблюдение");
    loop {
        s.read_exact(&mut header).await?;
        let n = u16::from_str_radix(std::str::from_utf8(&header)?, 16)?;
        s.read_exact(&mut vec![0; n as usize]).await?;
        sleep(Duration::from_millis(120)).await;
        notify()
    }
}
