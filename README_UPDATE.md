# Інструкція оновлення YukonRP Launcher (`H:\launcher`)

Репозиторій GitHub: `https://github.com/oleksiikolovanov-coder/yukon-launcher`

## 1. Як швидко змінити IP / порт сервера або відкрити сервер (без перезбірки клієнта!)
1. Відкрий файл `H:\launcher\servers.json`.
2. Зміни `ip`, `port` або `open: true/false` потрібного сервера (наприклад `test` → `79.108.161.23:22003`).
3. Запуш зміни в GitHub:
   ```powershell
   cd H:\launcher
   git add servers.json
   git commit -m "Update server IP"
   git push origin main
   ```
   **Готово!** У всіх гравців лаунчер сам завантажує свіжий `servers.json` при запуску — клієнт чіпати не треба.

## 2. Як випустити нову версію лаунчера + установщика (`YukonRPLauncher_Setup.exe`)
Виконай одну команду в PowerShell:
```powershell
cd H:\launcher
powershell -ExecutionPolicy Bypass -File .\publish_launcher.ps1 -Notes "Опис змін"
```
Скрипт автоматично:
1. Підніме версію в `version.json` та `src\UpdaterEngine.cs`.
2. Перезбере `YukonRPLauncher.exe` та установщик `dist\YukonRPLauncher_Setup.exe`.
3. Запушить усе в GitHub і створить GitHub Release із новим `.exe` та установщиком.
4. Усі встановлені лаунчери гравців **автоматично оновляться** при наступному запуску.
