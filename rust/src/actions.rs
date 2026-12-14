use super::*;
impl AppState {
    pub fn profiles(&mut self, l: &Link) {
        let all = self.store.data.all();
        let i = self.store.data.active();
        l.set_profiles(strings(all.iter().map(|p| p.name.clone())));
        l.set_active(i as i32);
        l.set_quality(QUALITY[all[i].index()].into());
        self.edit(l, i as i32, false);
        if !self.store.warning.is_empty() {
            l.set_message(self.store.warning.clone().into());
            l.set_error(true)
        }
    }
    fn edit(&self, l: &Link, i: i32, copy: bool) {
        let all = self.store.data.all();
        let Some(p) = all.get(i as usize) else { return };
        l.set_editing(if copy { -1 } else { i });
        l.set_profile_name(
            if copy {
                format!("{} — копия", p.name)
            } else {
                p.name.clone()
            }
            .into(),
        );
        l.set_preset(p.index() as i32);
        let (size, dpi) = p.size();
        l.set_size(size.into());
        l.set_dpi(dpi.into());
        l.set_awake(p.flag("--keep-active"));
        l.set_flags(
            p.extra_flags
                .iter()
                .filter(|f| !f.starts_with("--new-display=") && *f != "--keep-active")
                .cloned()
                .collect::<Vec<_>>()
                .join("\n")
                .into(),
        );
        self.preview(l)
    }
    fn draft(&self, l: &Link) -> Result<StreamProfile> {
        let mut flags: Vec<_> = l
            .get_flags()
            .lines()
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .map(str::to_owned)
            .collect();
        let screen = display(&l.get_size(), &l.get_dpi())?;
        if screen != "--new-display" {
            flags.push(screen)
        }
        if l.get_awake() {
            flags.push("--keep-active".into())
        }
        Ok(StreamProfile {
            name: l.get_profile_name().trim().into(),
            preset: PRESETS
                .get(l.get_preset() as usize)
                .context("Выберите пресет")?
                .to_string(),
            extra_flags: flags,
        })
    }
    fn preview(&self, l: &Link) {
        let text = self
            .draft(l)
            .and_then(|profile| {
                LaunchRequest {
                    serial: "…".into(),
                    profile,
                    display: Some("--new-display".into()),
                    package: None,
                    audio: None,
                    awake: None,
                }
                .args()
            })
            .map(|args| args[2..].join(" "))
            .unwrap_or_else(|e| e.to_string());
        l.set_preview(text.into())
    }
    pub fn modify(&mut self, l: &Link, op: &str, i: i32) -> Result<()> {
        let mut data = self.store.data.clone();
        match op {
            "active" => {
                data.active_profile = data
                    .all()
                    .get(i as usize)
                    .context("Выберите профиль")?
                    .name
                    .clone()
            }
            "delete" => {
                ensure!(
                    i >= 3 && (i as usize) < data.all().len(),
                    "Встроенный профиль нельзя удалить"
                );
                if data.active() == i as usize {
                    data.active_profile = NAMES[0].into()
                }
                data.profiles.remove(i as usize - 3);
            }
            _ => {
                let p = self.draft(l)?;
                data.active_profile = p.name.clone();
                if i < 0 {
                    data.profiles.push(p)
                } else {
                    ensure!(i >= 3, "Сначала создайте копию");
                    *data
                        .profiles
                        .get_mut(i as usize - 3)
                        .context("Профиль изменён")? = p
                }
            }
        }
        data.validate()?;
        let r = self.store.store(data);
        self.profiles(l);
        r?;
        info(l, "Профиль сохранён");
        Ok(())
    }
    fn history(&mut self, l: &Link) {
        self.logs = diagnostics::history(&self.store.root);
        l.set_history(strings(self.logs.clone()));
        l.set_record_index(0);
        l.set_file_index(0);
        self.log(l)
    }
    fn folder(&self, l: &Link) -> PathBuf {
        let mut dir = self.store.root.join("diagnostics");
        if let Some(name) = self.logs.get(l.get_record_index() as usize) {
            dir.push(name)
        }
        dir
    }
    fn log(&mut self, l: &Link) {
        self.log_revision += 1;
        let rev = self.log_revision;
        let dir = self.folder(l);
        l.set_findings("".into());
        l.set_contents("".into());
        if self.logs.is_empty() {
            return;
        }
        let Some(name) = diagnostics::FILES.get(l.get_file_index() as usize) else {
            return;
        };
        tokio::task::spawn_blocking(move || {
            let text = diagnostics::preview(&dir.join(name)).unwrap_or_else(|e| e.to_string());
            post(move |a, l| {
                if a.log_revision == rev {
                    l.set_contents(text.into())
                }
                Ok(())
            });
            let summary =
                diagnostics::analyze(&dir.join("logcat.txt")).unwrap_or_else(|e| e.to_string());
            post(move |a, l| {
                if a.log_revision == rev {
                    l.set_findings(summary.into())
                }
                Ok(())
            })
        });
    }
    fn record(&mut self, l: &Link) -> Result<()> {
        if let Some(rec) = &self.recorder {
            rec.cancel();
            l.set_recording("Сохранение…".into());
            return Ok(());
        }
        ensure!(l.get_ready(), "Подключите телефон");
        let stop = CancellationToken::new();
        self.recorder = Some(stop.clone());
        let tools = self.tools.clone();
        let s = self.selected.clone();
        let root = self.store.root.clone();
        l.set_recording("Получение снимка сети…".into());
        tokio::spawn(async move {
            let result = tools
                .capture(&s, &root, &stop, || {
                    post(|_, l| {
                        l.set_recording("Идёт запись. Повторите проблему на телефоне.".into());
                        Ok(())
                    })
                })
                .await;
            post(move |a, l| {
                a.recorder = None;
                l.set_recording("".into());
                a.history(l);
                info(l, result?);
                Ok(())
            })
        });
        Ok(())
    }
    pub fn action(&mut self, l: &Link, op: &str, i: i32) -> Result<()> {
        if l.get_closing() && !matches!(op, "confirm" | "dismiss") {
            return Ok(());
        }
        if !l.get_dialog().is_empty() && !matches!(op, "confirm" | "dismiss" | "discover" | "close")
        {
            return Ok(());
        }
        if !matches!(op, "filter" | "preview") {
            info(l, "")
        }
        match op {
            "nav" => match i {
                1 => {
                    self.filter(l);
                    if l.get_can_app() && !self.cache.contains_key(&self.selected) && l.get_free() {
                        self.load_apps(l)?
                    }
                }
                4 => self.history(l),
                _ => {}
            },
            "choose" => {
                if let Some(d) = self.rows.get(i as usize) {
                    if !d.ready() {
                        l.set_selected(
                            self.rows
                                .iter()
                                .position(|x| x.serial == self.selected)
                                .map_or(-1, |idx| idx as i32),
                        );
                        anyhow::bail!("{}", d.status());
                    }
                    self.selected = d.serial.clone();
                    self.update(l, self.raw.clone())
                }
            }
            "wireless" => {
                l.set_dialog("wireless".into());
                l.set_pairing(false);
                l.set_address("".into());
                self.discover(l)
            }
            "discover" => self.discover(l),
            "disconnect" => {
                self.set_choices(l);
                l.set_dialog("disconnect".into())
            }
            "confirm" => self.confirm(l)?,
            "dismiss" => {
                if l.get_dialog() == "force" {
                    self.force.clear();
                    l.set_closing(false)
                }
                if matches!(l.get_dialog().as_str(), "wireless" | "disconnect")
                    && let Some(job) = &self.job
                {
                    job.cancel()
                }
                self.dismiss(l)
            }
            "cancel" => {
                if let Some(job) = &self.job {
                    job.cancel()
                }
            }
            "close" => {
                if self.sessions.is_empty() && self.job.is_none() && self.recorder.is_none() {
                    self.exit(l)
                } else {
                    l.set_dialog("exit".into())
                }
            }
            "app" | "virtual" | "mirror" | "options" => self.prepare(l, op, i)?,
            "show" => self.stop(i, "show"),
            "stop" => self.stop(i, "stop"),
            "filter" => self.filter(l),
            "apps" => self.load_apps(l)?,
            "copy" | "edit" => self.edit(l, i, op == "copy"),
            "save" => self.modify(l, op, l.get_editing())?,
            "active" => self.modify(l, op, i)?,
            "preview" => self.preview(l),
            "reload" => {
                self.store.reload();
                self.profiles(l)
            }
            "export" => info(l, format!("Сохранено в {}", self.store.export()?.display())),
            "theme" => {
                self.store.prefs.theme = i;
                self.store.settings()?
            }
            "apply" => {
                self.store.prefs.adb = l.get_adb().to_string();
                self.store.prefs.scrcpy = l.get_scrcpy().to_string();
                self.store.settings()?;
                self.configure(l)
            }
            "pick-dir" | "pick-file" | "pick-tools" => {
                let pick = op.to_owned();
                tokio::task::spawn_blocking(move || {
                    let dialog = rfd::FileDialog::new();
                    let Some(path) = (if pick == "pick-file" {
                        dialog.pick_file()
                    } else {
                        dialog.pick_folder()
                    }) else {
                        return;
                    };
                    post(move |_, l| {
                        if pick == "pick-tools" {
                            l.set_adb(path.join("adb.exe").to_string_lossy().as_ref().into());
                            l.set_scrcpy(path.join("scrcpy.exe").to_string_lossy().as_ref().into())
                        } else {
                            l.set_local(path.to_string_lossy().as_ref().into())
                        }
                        Ok(())
                    })
                });
            }
            "folder" => {
                let dir = if i == 1 {
                    self.folder(l)
                } else {
                    self.store.root.clone()
                };
                std::fs::create_dir_all(&dir)?;
                std::process::Command::new(
                    PathBuf::from(env::var_os("WINDIR").context("WINDIR")?).join("explorer.exe"),
                )
                .arg(dir)
                .spawn()?;
            }
            "record" => self.record(l)?,
            "log" => self.log(l),
            "transfer" => {
                let s = self.selected.clone();
                let tools = self.tools.clone();
                let local = l.get_local().to_string();
                let remote = l.get_remote().to_string();
                let down = l.get_download();
                self.task(
                    l,
                    "Передача файла…",
                    Cancellation::Cleanup,
                    |stop| async move {
                        if down {
                            tools.receive(&s, &remote, &local, &stop).await
                        } else {
                            tools.send(&s, &local, &remote, &stop).await
                        }
                    },
                    |_, l, path| {
                        info(l, format!("Передано в {path}"));
                        Ok(())
                    },
                )?
            }
            _ => {}
        }
        Ok(())
    }
}
