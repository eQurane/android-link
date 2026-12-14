use crate::{
    core::{AndroidApp, LaunchRequest, parse_apps},
    platform,
    process::{Tools, run, spawn, tail},
};
use anyhow::{Result, ensure};
use std::time::Instant;
use tokio::{
    process::Child,
    time::{Duration, timeout},
};
#[derive(Clone)]
pub struct Session {
    pub id: i32,
    pub serial: String,
    pub label: String,
    pub started: Instant,
    pub args: Vec<String>,
    pub pid: u32,
}
impl Session {
    pub fn elapsed(&self) -> String {
        let secs = self.started.elapsed().as_secs();
        format!("{:02}:{:02}:{:02}", secs / 3600, secs / 60 % 60, secs % 60)
    }
}
impl Tools {
    pub async fn apps(&self, serial: &str) -> Result<Vec<AndroidApp>> {
        self.ensure(serial).await?;
        let result = run(
            &self.scrcpy,
            &[
                &format!("--serial={serial}"),
                "--pause-on-exit=false",
                "--list-apps",
            ],
            Some(&self.adb),
            None,
            30,
        )
        .await?;
        let list = parse_apps(&result);
        ensure!(
            !list.is_empty(),
            "Не удалось прочитать приложения. Проверьте версию scrcpy."
        );
        Ok(list)
    }
    pub async fn start(
        &self,
        id: i32,
        mut request: LaunchRequest,
        sessions: &[Session],
    ) -> Result<(Session, Child)> {
        self.ensure(&request.serial).await?;
        if request.audio.is_none() && sessions.iter().any(|s| s.serial == request.serial) {
            request.audio = Some(false)
        }
        let args = request.args()?;
        for a in &args {
            if a == "--keep-active" {
                ensure!(
                    self.help.contains(a),
                    "Установленный scrcpy не поддерживает --keep-active"
                )
            }
            if ["--record=", "--port=", "--tunnel-port="]
                .iter()
                .any(|p| a.starts_with(p))
            {
                ensure!(
                    !sessions
                        .iter()
                        .any(|s| s.args.iter().any(|f| f.eq_ignore_ascii_case(a))),
                    "Путь записи или порт занят другим сеансом"
                )
            }
        }
        let child = spawn(
            &self.scrcpy,
            &args.iter().map(String::as_str).collect::<Vec<_>>(),
            Some(&self.adb),
            false,
        )?;
        let label = request.package.unwrap_or_else(|| {
            if request.display.is_some() {
                "Виртуальный дисплей"
            } else {
                "Основной экран"
            }
            .into()
        });
        Ok((
            Session {
                id,
                serial: request.serial,
                label,
                started: Instant::now(),
                args,
                pid: child.id().unwrap(),
            },
            child,
        ))
    }
}
pub async fn watch(
    mut child: Child,
    mut commands: tokio::sync::mpsc::UnboundedReceiver<&'static str>,
    mut stalled: impl FnMut(),
) -> Result<()> {
    let stdout = tokio::spawn(tail(child.stdout.take().unwrap(), 8192));
    let stderr = tokio::spawn(tail(child.stderr.take().unwrap(), 8192));
    let pid = child.id().unwrap();
    let status = loop {
        tokio::select! {
        s=child.wait()=>break s?,
        command=commands.recv()=>match command{
        Some("show")=>{platform::window(pid,false);},
        Some("stop")=>{
        if platform::window(pid,true)&&let Ok(s)=timeout(Duration::from_secs(4),child.wait()).await{break s?}
        stalled()
        },
        _=>{child.kill().await?;return Ok(())}
        }}
    };
    if !status.success() {
        let text = timeout(Duration::from_secs(1), async {
            format!(
                "{} {}",
                stderr.await.unwrap_or_default(),
                stdout.await.unwrap_or_default()
            )
        })
        .await
        .unwrap_or_default();
        anyhow::bail!(
            "scrcpy завершился с ошибкой. {}",
            text.chars()
                .rev()
                .take(400)
                .collect::<Vec<_>>()
                .into_iter()
                .rev()
                .collect::<String>()
        )
    }
    Ok(())
}
