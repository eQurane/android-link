#![windows_subsystem = "windows"]
use android_link_slint::{
    adb::{self, AndroidDevice},
    core::*,
    diagnostics, platform,
    process::Tools,
    scrcpy::{self, Session},
    storage::{self, Store},
};
use anyhow::{Context, Result, ensure};
use slint::{ComponentHandle, Model, ModelRc, SharedString, VecModel};
use std::{cell::RefCell, collections::HashMap, env, path::PathBuf, time::Duration};
use tokio::sync::mpsc;
use tokio_util::sync::CancellationToken;

slint::include_modules!();
mod actions;
mod streams;

enum Cancellation {
    Immediate,
    Cleanup,
}
struct AppState {
    store: Store,
    tools: Tools,
    test: bool,
    raw: Vec<AndroidDevice>,
    rows: Vec<AndroidDevice>,
    selected: String,
    monitor: CancellationToken,
    generation: u64,
    refreshing: bool,
    pending: bool,
    wireless: CancellationToken,
    choices: Vec<AndroidDevice>,
    cache: HashMap<String, Vec<AndroidApp>>,
    filtered: Vec<AndroidApp>,
    sessions: Vec<Session>,
    commands: HashMap<i32, mpsc::UnboundedSender<&'static str>>,
    next: i32,
    launch: Option<LaunchRequest>,
    force: Vec<i32>,
    job: Option<CancellationToken>,
    recorder: Option<CancellationToken>,
    logs: Vec<String>,
    log_revision: u64,
}
// All application state and Slint models stay on the UI thread. Workers only
// post owned results. A single entry point also handles errors and shutdown.
thread_local! {static APP:RefCell<Option<(AppWindow,AppState)>>=const{RefCell::new(None)};}
fn dispatch(f: impl FnOnce(&mut AppState, &Link) -> Result<()>) {
    APP.with_borrow_mut(|cell| {
        let Some((ui, state)) = cell else { return };
        let l = ui.global::<Link>();
        if let Err(e) = f(state, &l) {
            let msg = format!("{e:#}");
            l.set_error(true);
            l.set_message(msg.clone().into());
            let root = state.store.root.clone();
            tokio::task::spawn_blocking(move || storage::log(&root, &msg));
        }
        if l.get_closing()
            && state.job.is_none()
            && state.recorder.is_none()
            && state.sessions.is_empty()
        {
            let size = ui.window().size().to_logical(ui.window().scale_factor());
            state.store.prefs.width = size.width as u32;
            state.store.prefs.height = size.height as u32;
            let _ = state.store.settings();
            let _ = slint::quit_event_loop();
        }
    })
}
fn post(f: impl FnOnce(&mut AppState, &Link) -> Result<()> + Send + 'static) {
    let _ = slint::invoke_from_event_loop(move || dispatch(f));
}
fn strings(items: impl IntoIterator<Item = String>) -> ModelRc<SharedString> {
    ModelRc::new(VecModel::from(
        items
            .into_iter()
            .map(SharedString::from)
            .collect::<Vec<_>>(),
    ))
}
fn info(l: &Link, text: impl Into<SharedString>) {
    l.set_error(false);
    l.set_message(text.into())
}
impl AppState {
    fn new(store: Store, test: bool) -> Self {
        Self {
            store,
            test,
            tools: Tools::default(),
            raw: vec![],
            rows: vec![],
            selected: String::new(),
            monitor: CancellationToken::new(),
            generation: 0,
            refreshing: false,
            pending: false,
            wireless: CancellationToken::new(),
            choices: vec![],
            cache: HashMap::new(),
            filtered: vec![],
            sessions: vec![],
            commands: HashMap::new(),
            next: 0,
            launch: None,
            force: vec![],
            job: None,
            recorder: None,
            logs: vec![],
            log_revision: 0,
        }
    }
    fn task<V: Send + 'static, F: Future<Output = Result<V>> + Send + 'static>(
        &mut self,
        l: &Link,
        title: &str,
        cancellation: Cancellation,
        work: impl FnOnce(CancellationToken) -> F,
        done: impl FnOnce(&mut Self, &Link, V) -> Result<()> + Send + 'static,
    ) -> Result<()> {
        ensure!(
            self.job.is_none() && !l.get_closing(),
            "Дождитесь завершения операции"
        );
        let token = CancellationToken::new();
        self.job = Some(token.clone());
        info(l, "");
        l.set_busy(title.into());
        let future = work(token.clone());
        let cleanup = matches!(cancellation, Cancellation::Cleanup);
        tokio::spawn(async move {
            let result = if cleanup {
                future.await
            } else {
                tokio::select! {r=future=>r,_=token.cancelled()=>Err(anyhow::anyhow!("Операция отменена"))}
            };
            post(move |a, l| {
                a.job = None;
                l.set_busy("".into());
                if token.is_cancelled() && !cleanup {
                    info(l, "Операция отменена");
                    return Ok(());
                }
                done(a, l, result?)
            })
        });
        Ok(())
    }
    fn configure(&mut self, l: &Link) {
        self.monitor.cancel();
        self.monitor = CancellationToken::new();
        self.generation += 1;
        let gen_id = self.generation;
        self.refreshing = false;
        self.pending = false;
        self.cache.clear();
        self.tools = Tools::default();
        self.update(l, vec![]);
        l.set_device("Поиск инструментов…".into());
        let prefs = self.store.prefs.clone();
        let test = self.test;
        tokio::spawn(async move {
            let tools = Tools::discover(&prefs.adb, &prefs.scrcpy).await;
            post(move |a, l| {
                if a.generation != gen_id {
                    return Ok(());
                }
                l.set_adb_info(format!("{}   {}", tools.a_version, tools.adb.display()).into());
                l.set_scrcpy_info(
                    format!("{}   {}", tools.s_version, tools.scrcpy.display()).into(),
                );
                a.tools = tools;
                a.update(l, vec![]);
                if !l.get_has_adb() {
                    return Ok(());
                }
                a.refresh();
                let stop = a.monitor.clone();
                tokio::spawn(async move {
                    let poll = test
                        || env::var_os("ANDROID_ADB_SERVER_PORT").is_some()
                        || env::var_os("ADB_SERVER_SOCKET").is_some();
                    let notify = move || {
                        post(move |a, _| {
                            if a.generation == gen_id {
                                a.refresh()
                            }
                            Ok(())
                        })
                    };
                    let stream = async {
                        loop {
                            if !poll {
                                let _ = adb::track(5037, notify).await;
                            }
                            tokio::time::sleep(Duration::from_millis(3500)).await;
                            notify()
                        }
                    };
                    tokio::select! {_=stop.cancelled()=>{},_=stream=>{}}
                });
                Ok(())
            })
        });
    }
    fn refresh(&mut self) {
        if self.refreshing {
            self.pending = true;
            return;
        }
        self.refreshing = true;
        let tools = self.tools.clone();
        let generation = self.generation;
        tokio::spawn(async move {
            let result = tools.connections().await;
            post(move |a, l| {
                if a.generation != generation {
                    return Ok(());
                }
                a.refreshing = false;
                if a.pending {
                    a.pending = false;
                    a.refresh()
                }
                match result {
                    Ok(raw) => {
                        if a.raw != raw || l.get_selected() < 0 {
                            a.update(l, raw)
                        }
                    }
                    Err(e) => {
                        a.update(l, vec![]);
                        l.set_status(e.to_string().into());
                    }
                }
                Ok(())
            })
        });
    }
    fn update(&mut self, l: &Link, raw: Vec<AndroidDevice>) {
        self.cache
            .retain(|s, _| raw.iter().any(|d| d.ready() && d.serial == *s));
        let old = self
            .raw
            .iter()
            .find(|d| d.serial == self.selected && d.wifi())
            .map(|d| d.endpoint.clone());
        self.rows = adb::visible(&raw, &self.selected);
        self.raw = raw;
        if !self
            .rows
            .iter()
            .any(|d| d.ready() && d.serial == self.selected)
            && let Some(alias) = self
                .rows
                .iter()
                .find(|d| d.ready() && d.wifi() && Some(&d.endpoint) == old.as_ref())
        {
            self.selected = alias.serial.clone()
        }
        self.selected = adb::select(&self.rows, &self.selected);
        let index = self.rows.iter().position(|d| d.serial == self.selected);
        let active = index.map(|i| &self.rows[i]).or_else(|| {
            if self.rows.len() == 1 {
                self.rows.first()
            } else {
                None
            }
        });
        l.set_devices(strings(self.rows.iter().map(|d| {
            format!(
                "{} · {} · {} · {}",
                d.name,
                d.link(),
                d.status(),
                d.endpoint
            )
        })));
        l.set_selected(index.map_or(-1, |i| i as i32));
        l.set_has_adb(!self.tools.adb.as_os_str().is_empty());
        l.set_ready(index.is_some());
        l.set_device(
            active
                .map_or_else(
                    || {
                        if self.rows.is_empty() {
                            "Нет устройств"
                        } else {
                            "Выберите устройство"
                        }
                        .to_owned()
                    },
                    |d| d.name.clone(),
                )
                .into(),
        );
        l.set_status(
            active
                .map_or_else(
                    || {
                        if l.get_has_adb() {
                            "Ожидание подключения"
                        } else {
                            "ADB не найден"
                        }
                        .to_owned()
                    },
                    |d| format!("{}  ·  {}  ·  {}", d.status(), d.link(), d.endpoint),
                )
                .into(),
        );
        l.set_can_stream(l.get_ready() && !self.tools.scrcpy.as_os_str().is_empty());
        l.set_can_display(l.get_can_stream() && self.tools.help.contains("--new-display"));
        l.set_can_app(
            l.get_can_display()
                && self.tools.help.contains("--start-app")
                && self.tools.help.contains("--list-apps"),
        );
        l.set_can_awake(self.tools.help.contains("--keep-active"));
        if l.get_dialog() != "disconnect" {
            self.set_choices(l)
        }
        self.filter(l);
        if l.get_page() == 1
            && l.get_can_app()
            && self.job.is_none()
            && !self.cache.contains_key(&self.selected)
        {
            let _ = self.load_apps(l);
        }
    }
    fn set_choices(&mut self, l: &Link) {
        self.choices = self.raw.iter().filter(|d| d.wifi()).cloned().collect();
        self.choices.sort_by_key(|d| d.serial != self.selected);
        l.set_connections(strings(
            self.choices
                .iter()
                .map(|d| format!("{} · {} · {}", d.name, d.serial, d.status())),
        ));
        l.set_connection(0)
    }
    fn discover(&mut self, l: &Link) {
        self.wireless.cancel();
        self.wireless = CancellationToken::new();
        let token = self.wireless.clone();
        let tools = self.tools.clone();
        let pair = l.get_pairing();
        l.set_services(ModelRc::default());
        tokio::spawn(async move {
            loop {
                let found = tokio::select! {_=token.cancelled()=>break,v=tools.services()=>v};
                let token = token.clone();
                post(move |_, l| {
                    if token.is_cancelled() {
                        return Ok(());
                    }
                    let eps: Vec<_> = found
                        .into_iter()
                        .filter(|s| s.pair == pair)
                        .map(|s| s.endpoint)
                        .collect();
                    if eps.len() == 1 && l.get_address().is_empty() {
                        l.set_address(eps[0].clone().into())
                    }
                    if !l
                        .get_services()
                        .iter()
                        .map(|s| s.to_string())
                        .eq(eps.iter().cloned())
                    {
                        l.set_services(strings(eps))
                    }
                    Ok(())
                });
                tokio::time::sleep(Duration::from_secs(2)).await;
            }
        });
    }
    fn dismiss(&mut self, l: &Link) {
        self.wireless.cancel();
        l.set_dialog("".into());
        l.set_pin("".into());
        self.launch = None;
        self.set_choices(l)
    }
}
fn main() -> Result<()> {
    let runtime = tokio::runtime::Builder::new_multi_thread()
        .worker_threads(3)
        .enable_all()
        .build()?;
    let _guard = runtime.enter();
    let args: Vec<_> = env::args().collect();
    let test = args.get(1).is_some_and(|s| s == "--test-ui");
    let temp = if test {
        Some(tempfile::tempdir()?)
    } else {
        None
    };
    let root = if let Some(dir) = &temp {
        dir.path().to_owned()
    } else {
        PathBuf::from(env::var_os("LOCALAPPDATA").context("LOCALAPPDATA")?)
            .join("AndroidLink-Slint")
    };
    let mut store = Store::open(root);
    if test && let Some(path) = args.get(2) {
        store.prefs.adb = path.clone();
        store.prefs.scrcpy = path.clone();
    }
    let ui = AppWindow::new()?;
    if store.prefs.width >= 700 && store.prefs.height >= 440 {
        ui.window().set_size(slint::LogicalSize::new(
            store.prefs.width.min(3840) as f32,
            store.prefs.height.min(2160) as f32,
        ))
    }
    let l = ui.global::<Link>();
    l.set_version(env!("CARGO_PKG_VERSION").into());
    l.set_hc(platform::contrast());
    l.set_theme(store.prefs.theme);
    l.set_adb(store.prefs.adb.clone().into());
    l.set_scrcpy(store.prefs.scrcpy.clone().into());
    l.on_act(|name, i| dispatch(|a, l| a.action(l, name.as_str(), i)));
    ui.window().on_close_requested(|| {
        dispatch(|a, l| a.action(l, "close", 0));
        slint::CloseRequestResponse::KeepWindowShown
    });
    APP.set(Some((ui.clone_strong(), AppState::new(store, test))));
    dispatch(|a, l| {
        a.profiles(l);
        a.configure(l);
        Ok(())
    });
    let timer = slint::Timer::default();
    timer.start(slint::TimerMode::Repeated, Duration::from_secs(1), || {
        dispatch(|a, l| {
            l.set_hc(platform::contrast());
            if !a.sessions.is_empty() {
                a.draw(l)
            }
            Ok(())
        })
    });
    ui.show()?;
    // Winit applies the actual monitor scale and preferred size on its first event.
    let shown = ui.as_weak();
    slint::Timer::single_shot(Duration::from_millis(60), move || {
        let Some(ui) = shown.upgrade() else { return };
        let w = ui.window();
        if let Some((left, top, ww, wh)) = platform::work_area() {
            let s = w.size();
            let space = (60.0 * w.scale_factor()) as u32;
            let width = s.width.min(ww.saturating_sub(space));
            let height = s.height.min(wh.saturating_sub(space));
            if width < s.width || height < s.height {
                w.set_size(slint::PhysicalSize::new(width, height));
            }
            let pos = w.position();
            if pos.x + width as i32 + 16 > left + ww as i32
                || pos.y + height as i32 + space as i32 > top + wh as i32
            {
                w.set_position(slint::PhysicalPosition::new(
                    left + ((ww - width) / 2) as i32,
                    top + ((wh - height).saturating_sub(space) / 2) as i32,
                ));
            }
        }
    });
    slint::run_event_loop()?;
    ui.hide()?;
    APP.set(None);
    Ok(())
}
