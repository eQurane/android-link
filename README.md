# Android Link

Управляйте Android с компьютера на Windows 11 x64. Подключите телефон по USB или Wi-Fi, откройте его экран в окне или запустите отдельное приложение на виртуальном дисплее.

**[Скачать для Windows x64](https://github.com/eQurane/android-link/releases/latest)** · [Первое подключение](docs/quickstart.md) · [История версий](CHANGELOG.md)

![Главное окно Android Link с подключённым тестовым телефоном](docs/home.png)

## Начало работы

1. Установите [scrcpy для Windows вместе с ADB](https://github.com/Genymobile/scrcpy/blob/master/doc/windows.md). Оба инструмента нужны отдельно.
2. Распакуйте ZIP и запустите `AndroidLink.exe`. Если программа не нашла scrcpy, укажите его папку в «Настройках».
3. Включите отладку по USB на телефоне и подтвердите подключение. Для Wi-Fi на Android 11 и новее выберите «Подключить» → «Сопряжение по коду».
4. Нажмите «Транслировать экран» или выберите приложение в разделе «Приложения».

Устанавливать .NET и Rust не требуется. Сборка без цифровой подписи. Рядом с ZIP в релизе есть файл SHA‑256 для проверки загрузки.

## Возможности

- Запускайте несколько сеансов scrcpy, управляйте звуком и выбирайте размер виртуального дисплея.
- Сохраняйте настройки в профилях и переключайтесь между ними.
- Передавайте файлы и записывайте logcat для диагностики. Перед отправкой журналов проверьте их на личные данные.

<details>
<summary>Выбор приложений на тестовом устройстве</summary>

![Список приложений Android с поиском по имени и пакету](docs/apps.png)

</details>

## Версии

Основная ветка [master](https://github.com/eQurane/android-link/tree/master) развивается на Rust и [Slint](https://slint.dev/). Версия 1.0.1 стала последней для C# и WinUI 3. [Архивный выпуск .NET](https://github.com/eQurane/android-link/releases/tag/v1.0.1-dotnet) и его [исходники](https://github.com/eQurane/android-link/tree/dotnet) останутся доступны.

Данные двух версий хранятся раздельно. Как перенести профили, описано в [инструкции](docs/quickstart.md). [Сравнение с WinUI](verification.md) проводилось на предварительной сборке.

## Сборка из репозитория


Из корня в новом процессе PowerShell 7.2+ выполните

~~~powershell
pwsh -File ./publish.ps1 -Bootstrap
~~~

Скрипт скачивает Rust GNU 1.100.1 и MinGW-w64 в .tools, проверяет контрольные суммы, запускает проверки и собирает ZIP в artifacts. Если локальные инструменты и кэш уже заполнены, выполните

~~~powershell
pwsh -File ./publish.ps1 -Offline
~~~

Зависимости зафиксированы в Cargo.lock. Воспроизводимость касается версий и процедуры сборки. Время сборки и метаданные ZIP могут отличаться.

Для разработки откройте PowerShell в корне и выполните

~~~powershell
$env:RUSTUP_HOME="$pwd\.tools\rustup"
$env:CARGO_HOME="$pwd\.tools\cargo"
$env:CARGO_TARGET_DIR="$pwd\.tools\target"
$env:PATH="$env:CARGO_HOME\bin;$pwd\.tools\mingw64\bin;$env:PATH"
cargo test --release --locked
cargo clippy --release --all-targets --locked -- -D warnings
cargo fmt --check
cargo run --release --locked
~~~

Параметр --test-ui создаёт временную папку данных. Дополнительный аргумент задаёт путь к каталогу тестовых adb.exe и scrcpy.exe. Имитатор можно собрать из tests/fixture/main.rs через rustc. Для сравнения WinUI и Slint используйте measure.ps1 под Windows PowerShell 5.1 с параметрами -WinUI, -Slint и -Fake. Передавайте пути к двум EXE и к одной папке с имитаторами.

Вся логика находится в Rust. Вызовы интерфейса из фоновых задач проходят через очередь Slint. Окнами трансляции и декодированием занимается scrcpy. Интерфейс создан с [Slint](https://slint.dev/).

## Выпуск новой версии

1. Обновите версию в `Cargo.toml`, запись пакета в `Cargo.lock` и [историю версий](CHANGELOG.md).
2. Отправьте изменения в `master` и дождитесь успешной проверки Windows в GitHub Actions.
3. Создайте на проверенном коммите тег вида `v1.0.2` и отправьте его в `origin`. Версия тега должна совпадать с версией пакета.

Сценарий Release повторно запускает сборку и тесты, проверяет SHA‑256 и публикует архив и контрольную сумму в GitHub Releases. Архивная ветка `dotnet` не участвует в этом процессе.
