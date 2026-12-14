# Android Link для Windows 11 x64

Android Link управляет подключениями Android через ADB и запускает scrcpy в отдельных окнах. Поддерживаются USB и Wi-Fi, виртуальные дисплеи, запуск приложений, профили, передача файлов и диагностика.

В ветке `master` находится версия на Rust и Slint. Версия на C# и WinUI 3 сохранена в ветке `dotnet`. Консольный лаунчер `scrcpy-wireless.bat` доступен в обеих ветках.

## Сборка и запуск

Из корня репозитория в PowerShell 7.2 или новее выполните

~~~powershell
pwsh -File rust/publish.ps1 -Bootstrap
~~~

Скрипт подготовит инструменты в `.tools`, запустит тесты и создаст `artifacts/AndroidLink-Slint.exe` и portable ZIP. Для работы с телефоном установите [scrcpy с ADB](https://github.com/Genymobile/scrcpy/blob/master/doc/windows.md). При необходимости выберите папку с инструментами в настройках.

- [Подключение телефона и разработка](rust/README.md)
- [Сравнение с WinUI и результаты тестов](rust/verification.md)
