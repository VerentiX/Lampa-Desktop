# Lampa Desktop

Windows WPF-клиент Lampa VPN: подписка → сервер → одна кнопка подключения.

Мобильное приложение: [VerentiX/Lampa](https://github.com/VerentiX/Lampa).

## Возможности

- та же subscription URL, что на Android, включая полный JSON-автоконфиг `/auto/`
- User-Agent `Lampa-Desktop-SB`, sing-box JSON outbound subscriptions
- TUN по умолчанию (нужны права администратора)
- Для P0–P4 всегда используется режим «Полная»: через VPN идут Re:filter, геоблокированные для РФ сервисы, YouTube, Telegram, GitHub и Google Play; остальной трафик идёт напрямую. Для P5+ действует режим белых списков.
- удалённые бинарные SRS-списки обновляются и кешируются самим sing-box без перезапуска VPN
- раздельное туннелирование по Windows-приложениям
- локальные HTTP/SOCKS как запасной режим
- трей, автозапуск, watchdog `sing-box.exe` и автоматическая маршрутизация по активному P-приоритету
- пауза VPN во сне (Modern Standby) без холодного перезапуска ядра
- автоматическая проверка GitHub Releases, фоновая загрузка с прогрессом и установка из приложения (API сайта используется как резервный источник)
- одноразовая миграция старой подписки на User-Agent `Lampa-Desktop-SB`
- защита от параллельного запуска и остановка оставшегося процесса ядра Lampa перед новым стартом

## Сборка

Нужны [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) и Windows 10/11 x64.

```powershell
.\scripts\fetch-core.ps1
dotnet build .\Lampa.Desktop.slnx -c Release
```

Установщик (Inno Setup 6):

```powershell
.\packaging\build-installer.ps1
```

Готовый файл: `dist\LampaSetup.exe`. Тот же `AppId`, что у предыдущих сборок — ставится поверх старой версии.

Кастомное ядро sing-box-lx `1.14.3-lx.23-custom` хранится в проекте; Wintun при необходимости загружается скриптом. Старые `geoip.dat`/`geosite.dat` приложению не нужны. Пользователю установщика отдельно ничего ставить не нужно (.NET 8 внутри self-contained publish).

## Независимый фоновый процесс VPN

Начиная с 1.0.20, окно взаимодействует с `Lampa.ConnectionHost.exe --connection-host` через локальный named pipe, доступный текущему пользователю. Фоновый процесс владеет ядром, watchdog и мониторингом сна. Завершение процесса интерфейса не отключает VPN. Явные «Отключить» и «Выход» по-прежнему останавливают соединение. Это отдельный пользовательский процесс, а не служба Windows; перезагрузка или завершение сеанса Windows завершают его обычным образом.

Проверки без рабочей подписки и изменения системного прокси:

```powershell
dotnet run --project Lampa.Desktop.SmokeTest -c Release -- --reliability-tests
dotnet run --project Lampa.Desktop.SmokeTest -c Release -- --host-reliability-tests
```

Вторая проверка использует отдельные временные настройки и подставное ядро, аварийно завершает клиент и ядро и проверяет восстановление без интерфейса. Проход watchdog занимает около минуты.
