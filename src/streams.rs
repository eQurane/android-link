use super::*;
impl AppState {
    pub fn draw(&self, l: &Link) {
        let rows = self
            .sessions
            .iter()
            .map(|s| Row {
                key: s.id,
                title: s.label.clone().into(),
                detail: format!(
                    "{}   ·   {}",
                    s.serial,
                    if s.args.iter().any(|a| a == "--no-audio") {
                        "Без звука"
                    } else {
                        "Со звуком"
                    }
                )
                .into(),
                time: s.elapsed().into(),
            })
            .collect::<Vec<_>>();
        l.set_sessions(ModelRc::new(VecModel::from(rows)))
    }
    pub fn filter(&mut self, l: &Link) {
        let query = l.get_search().trim().to_lowercase();
        self.filtered = self
            .cache
            .get(&self.selected)
            .into_iter()
            .flatten()
            .filter(|item| {
                item.name.to_lowercase().contains(&query)
                    || item.package.to_lowercase().contains(&query)
            })
            .cloned()
            .collect();
        l.set_apps(ModelRc::new(VecModel::from(
            self.filtered
                .iter()
                .enumerate()
                .map(|(i, a)| Row {
                    key: i as i32,
                    title: a.name.clone().into(),
                    detail: a.package.clone().into(),
                    ..Default::default()
                })
                .collect::<Vec<_>>(),
        )));
        l.set_app_index(if self.filtered.is_empty() { -1 } else { 0 })
    }
    pub fn load_apps(&mut self, l: &Link) -> Result<()> {
        let tools = self.tools.clone();
        let serial = self.selected.clone();
        ensure!(l.get_can_app(), "Проверьте подключение и версию scrcpy");
        self.task(
            l,
            "Загрузка приложений…",
            Cancellation::Immediate,
            |_| async move {
                let apps = tools.apps(&serial).await?;
                Ok((serial, apps))
            },
            |a, l, (s, apps)| {
                if a.raw.iter().any(|d| d.ready() && d.serial == s) {
                    a.cache.insert(s, apps);
                }
                a.filter(l);
                if l.get_page() == 1 && l.get_can_app() && !a.cache.contains_key(&a.selected) {
                    a.load_apps(l)?
                }
                Ok(())
            },
        )
    }
    pub fn prepare(&mut self, l: &Link, mode: &str, i: i32) -> Result<()> {
        ensure!(l.get_can_stream(), "Проверьте подключение и путь к scrcpy");
        let profile = self.store.data.all()[self.store.data.active()].clone();
        let package = if mode == "app" {
            Some(
                self.filtered
                    .get(i as usize)
                    .context("Выберите приложение")?
                    .package
                    .clone(),
            )
        } else {
            None
        };
        let request = LaunchRequest {
            serial: self.selected.clone(),
            profile,
            package,
            display: None,
            audio: None,
            awake: None,
        };
        if mode == "mirror" {
            return self.launch_stream(l, request);
        }
        l.set_target(
            request
                .package
                .as_deref()
                .unwrap_or(if mode == "options" {
                    "Основной экран"
                } else {
                    "Новый дисплей"
                })
                .into(),
        );
        let (size, dpi) = request.profile.size();
        l.set_launch_size(size.into());
        l.set_launch_dpi(dpi.into());
        l.set_launch_awake(l.get_can_awake() && request.profile.flag("--keep-active"));
        l.set_launch_audio(
            !request.profile.flag("--no-audio")
                && !self.sessions.iter().any(|s| s.serial == self.selected),
        );
        self.launch = Some(request);
        l.set_dialog(mode.into());
        Ok(())
    }
    pub fn launch_stream(&mut self, l: &Link, req: LaunchRequest) -> Result<()> {
        let tools = self.tools.clone();
        let sessions = self.sessions.clone();
        self.next += 1;
        let id = self.next;
        self.task(
            l,
            "Запуск scrcpy…",
            Cancellation::Immediate,
            |_| async move { tools.start(id, req, &sessions).await },
            move |a, l, (session, child)| {
                let (tx, rx) = mpsc::unbounded_channel();
                a.commands.insert(id, tx);
                a.sessions.push(session);
                a.draw(l);
                l.set_page(0);
                tokio::spawn(async move {
                    let result = scrcpy::watch(child, rx, move || {
                        post(move |a, l| {
                            if a.commands.contains_key(&id) {
                                a.force.push(id);
                                l.set_dialog("force".into())
                            }
                            Ok(())
                        })
                    })
                    .await;
                    post(move |a, l| {
                        a.sessions.retain(|s| s.id != id);
                        a.commands.remove(&id);
                        a.force.retain(|s| *s != id);
                        if l.get_dialog() == "force" && a.force.is_empty() {
                            l.set_dialog("".into())
                        }
                        a.draw(l);
                        result
                    })
                });
                Ok(())
            },
        )
    }
    pub fn stop(&self, id: i32, command: &'static str) {
        if let Some(tx) = self.commands.get(&id) {
            let _ = tx.send(command);
        }
    }
    pub fn exit(&mut self, l: &Link) {
        l.set_closing(true);
        self.dismiss(l);
        if let Some(job) = &self.job {
            job.cancel()
        }
        if let Some(rec) = &self.recorder {
            rec.cancel()
        }
        for s in &self.sessions {
            self.stop(s.id, "stop")
        }
    }
    pub fn confirm(&mut self, l: &Link) -> Result<()> {
        let tools = self.tools.clone();
        match l.get_dialog().as_str() {
            "wireless" => {
                let ep = l.get_address().trim().to_string();
                let code = l.get_pin().to_string();
                l.set_pin("".into());
                let pair = l.get_pairing();
                self.task(
                    l,
                    if pair {
                        "Сопряжение…"
                    } else {
                        "Подключение…"
                    },
                    Cancellation::Immediate,
                    |_| async move {
                        if pair {
                            tools.pair(&ep, &code).await
                        } else {
                            tools.connect(&ep).await.map(Some)
                        }
                    },
                    |a, l, serial| {
                        if let Some(s) = serial {
                            a.selected = s;
                            a.dismiss(l);
                            a.raw.clear();
                            a.refresh();
                            info(l, "Устройство подключено")
                        } else {
                            l.set_pairing(false);
                            l.set_address("".into());
                            a.discover(l);
                            info(l, "Сопряжение выполнено. Укажите порт подключения.")
                        }
                        Ok(())
                    },
                )?
            }
            "disconnect" => {
                let d = self
                    .choices
                    .get(l.get_connection() as usize)
                    .context("Выберите подключение")?
                    .clone();
                ensure!(
                    !self.sessions.iter().any(|x| x.serial == d.serial),
                    "Сначала остановите сеансы этого подключения"
                );
                self.task(
                    l,
                    "Отключение Wi-Fi…",
                    Cancellation::Immediate,
                    |_| async move { Ok(tools.disconnect(&d).await) },
                    |a, l, r| {
                        a.refresh();
                        r?;
                        a.dismiss(l);
                        info(l, "Соединение отключено. Сопряжение сохранено.");
                        Ok(())
                    },
                )?
            }
            "virtual" | "app" | "options" => {
                let mut req = self.launch.clone().context("Выберите телефон")?;
                if l.get_dialog() != "options" {
                    req.display = Some(display(&l.get_launch_size(), &l.get_launch_dpi())?)
                }
                req.audio = Some(l.get_launch_audio());
                req.awake = Some(l.get_launch_awake());
                self.dismiss(l);
                self.launch_stream(l, req)?
            }
            "exit" => self.exit(l),
            "force" => {
                if let Some(id) = self.force.pop() {
                    self.stop(id, "force")
                }
                if self.force.is_empty() {
                    self.dismiss(l)
                }
            }
            "delete" => {
                self.dismiss(l);
                self.modify(l, "delete", l.get_editing())?
            }
            _ => {}
        }
        Ok(())
    }
}
