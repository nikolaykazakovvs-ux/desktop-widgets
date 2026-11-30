# «Лимиты нейросетей» для Windows и macOS

Виджет показывает окна расхода Claude Code, GPT / Codex, Kimi Code и Antigravity. Версия v0.3.1 поставляется со встроенным .NET и интерфейсом на русском языке.

## Установка и первый запуск

| Компьютер | Архив v0.3.1 | Что открыть |
| --- | --- | --- |
| Windows x64 | [Limits-win-x64.zip](https://github.com/nikolaykazakovvs-ux/desktop-widgets/releases/download/v0.3.1/Limits-win-x64.zip) | Распакуйте архив и откройте `LimitsXplat.exe`. Для переноса настроек WPF сначала выполните команду из следующего раздела. |
| Mac с чипом Apple | [Limits-osx-arm64.zip](https://github.com/nikolaykazakovvs-ux/desktop-widgets/releases/download/v0.3.1/Limits-osx-arm64.zip) | Распакуйте архив, перенесите `Лимиты.app` в «Программы» и откройте в Finder. |
| Mac с процессором Intel | [Limits-osx-x64.zip](https://github.com/nikolaykazakovvs-ux/desktop-widgets/releases/download/v0.3.1/Limits-osx-x64.zip) | Распакуйте архив, перенесите `Лимиты.app` в «Программы» и откройте в Finder. |

Какой у Mac процессор, можно посмотреть в меню Apple → «Об этом Mac». Сборки для Mac имеют подпись ad hoc без нотаризации Apple. Исполняемый файл для Windows без цифровой подписи. [Страница релиза](https://github.com/nikolaykazakovvs-ux/desktop-widgets/releases/tag/v0.3.1).

При первом запуске выберите **«Подписки…»** в карточке или меню значка. Включите сбор для нужных провайдеров. В чистой установке все источники выключены. Видимость карточки и разрешение на опрос задаются отдельно. Для авторизации используется установленное приложение провайдера или его CLI.

### Перенос настроек классического WPF-виджета

Если хотите перенести настройки Windows-виджета на .NET Framework 4.8, **до первого открытия нового приложения** запустите команду из папки распакованного v0.3.1. Подставьте каталог WPF с прежними `config.json` или `state.json`.

```powershell
.\LimitsXplat.exe --import-wpf-settings "C:\Widgets\LimitsWidget"
```

Импорт копирует поддерживаемые настройки в новый пользовательский `state.json` и открывает приложение. В их число входят положение, тема, порядок карточек, интервал обновления, выбор источников и их параметры. Установки хранят настройки раздельно. Если целевой `state.json` уже есть, импорт завершится без перезаписи. Кэш наблюдений и учётные данные исключены из переноса. [Исходный список переносимых полей](Limits.App/LegacyPreferences.cs) · [Классическая Windows-версия](../docs/limits-widget.md).

## Карточки и меню

В шапке **«Лимиты нейросетей»** находятся обновление, тема, закрепление, переключатель раскладки, меню и скрытие. **Вкладки** показывают логотипы включённых видимых провайдеров в одну прокручиваемую строку и выбранную карточку под ней. Между вкладками можно переходить стрелками. **Лента** показывает отдельные карточки подряд. Настройка вида, порядок карточек и выбранная вкладка сохраняются.

![Вкладки на Mac с выбранной карточкой GPT / Codex и тестовыми данными](../docs/images/limits-tabs-fixture.png)

Время в шапке относится к обновлению виджета. У каждого провайдера своё время и состояние наблюдения. Жест за шапку перемещает весь виджет. В ленте ручка карточки позволяет изменить её место. Клик по значку в трее или строке меню управляет настольным окном. Наведение открывает отдельный быстрый просмотр, где можно выбрать другую вкладку. Положение, выбор и видимость настольного окна при этом сохраняются.

Меню **«⋯»** и меню значка дают доступ к оформлению, параметрам и подпискам. Тема, размер, прозрачность и сброс порядка собраны в **«Внешний вид»**. Пункт **«Файлы виджета»** открывает настройки или их папку. На поддерживаемой платформе автозапуск включается явно в меню. [Общий стандарт и различия платформ](../docs/limits-widget-parity.md).

## Источники данных

| Провайдер | Что использует виджет |
| --- | --- |
| Claude Code | Локальный `claude` возвращает окна через `get_usage` или `/usage`. Когда CLI отсутствует или сообщает о выходе, может использоваться свежая запись истории Claude Desktop. Для возврата в CLI карточка предлагает штатный вход, если это действие доступно. |
| GPT / Codex | Локальный `codex app-server` сообщает окна лимитов и остаток бесплатных сбросов через `account/rateLimits/read`. Через `account/usage/read` поступает активность аккаунта за семь дней. Кнопка «Подробнее» открывает график и показатели. Просмотр сбросов ничего не расходует. |
| Kimi Code | Нужен вход именно в **Kimi Code CLI**. Если в карточке появилось «Войти в Kimi Code», нажмите кнопку и завершите штатный вход в браузере. Также можно выполнить `kimi login` и обновить виджет. У Kimi Desktop собственная сессия. Для опроса виджет запускает временный локальный сервер Kimi Code и завершает его после чтения. Видны полученные окна, доли месячного расхода, Booster и уровень аккаунта, когда их сообщает Kimi. |
| Antigravity | Установленный `agy` возвращает окна Gemini и Claude/GPT через `/usage`. Отдельный `/credits` даёт доступный остаток AI-кредитов Google. |

### Общие исходники с Windows WPF

| Исходник | Вызов в Windows WPF | Вызов в Avalonia |
|---|---|---|
| [ClaudeUsage.cs](../shared/limits-providers/ClaudeUsage.cs) — разбор `get_usage`, `/usage`, статуса входа и истории Claude Desktop | [ClaudeProvider.cs](../windows/limits-widget/src/Providers/ClaudeProvider.cs), [ClaudeAuth.cs](../windows/limits-widget/src/Providers/ClaudeAuth.cs) | [ClaudeParser.cs](Limits.Core/Claude/ClaudeParser.cs), [ClaudeCollector.cs](Limits.Core/Claude/ClaudeCollector.cs) |
| [CodexUsage.cs](../shared/limits-providers/CodexUsage.cs) и [CodexTokenActivity.cs](../shared/limits-providers/CodexTokenActivity.cs) — тариф, окна, пулы, доступные сбросы и статистика аккаунта | [CodexProvider.cs](../windows/limits-widget/src/Providers/CodexProvider.cs) | [CodexCollector.cs](Limits.Core/Codex/CodexCollector.cs) |
| [KimiUsage.cs](../shared/limits-providers/KimiUsage.cs) — разбор квот, Booster и признаков истёкшего входа | [KimiProvider.cs](../windows/limits-widget/src/Providers/KimiProvider.cs) | [KimiCollector.cs](Limits.Core/Kimi/KimiCollector.cs) |
| [AntigravityUsage.cs](../shared/limits-providers/AntigravityUsage.cs) — разбор окон Gemini и Claude/GPT, ответов о кредите Google | [AntigravityProvider.cs](../windows/limits-widget/src/Providers/AntigravityProvider.cs) | [AntigravityCollector.cs](Limits.Core/Antigravity/AntigravityCollector.cs) |

Обе реализации компилируют эти файлы и общие правила оформления деталей карточек из `shared/limits-providers`. Поведение запуска, поиска CLI, хранения данных и отрисовки зависит от оболочки. Оригинальный WPF-виджет сохраняет .NET Framework 4.8 и собственную поставку. [Сборка Avalonia](Limits.Core/Limits.Core.csproj) · [Сборка WPF](../windows/limits-widget/build.ps1).

## Снимок квот

Карточка и публикатор используют результат одного опроса. Снимок содержит окна подписок по контракту 1.0.0. Статистика токенов, доступные сбросы Codex, Booster Kimi и AI-кредиты Google выводятся в интерфейсе.

Если Claude CLI вернул процент без подтверждённого времени наблюдения, карточка показывает его с пометкой «время неизвестно». Для известного пула в снимок попадает `unknown` с пустыми долями и подтверждённым временем сброса, если оно есть. Окна только с названием модели остаются в карточке. История Claude сохраняет исходное время записи. Для свежих ответов Codex, Kimi и Antigravity используется подтверждённое получение данных. Если Antigravity передал начало эпохи Unix как служебную дату сброса, в снимке время сброса равно `null`. При очередной публикации обновляется время файла, а время наблюдения следует своему источнику.

| Система | Путь по умолчанию |
| --- | --- |
| Windows | `%LOCALAPPDATA%\DesktopWidgets\limits-xplat\telemetry\quotas-snapshot.json` |
| macOS | `~/Library/Application Support/DesktopWidgets/limits-xplat/telemetry/quotas-snapshot.json` |

Приоритет выбора каталога — аргумент `--telemetry-dir`, переменная `DESKTOP_WIDGETS_TELEMETRY_DIR`, затем путь из таблицы. Один процесс атомарно публикует снимок в выбранном каталоге. Привязка этого источника к каноническому каталогу Bridge требует согласования с потребителями. [Контракт телеметрии](../docs/ai-telemetry-contract.md) · [Действующий валидатор](../telemetry/tests/contract.py).

## Сборка и проверка

Из корня репозитория с установленным .NET SDK 10 можно собрать решение и запустить тесты.

```sh
dotnet build xplat/Limits.Xplat.sln -c Release
dotnet run --project xplat/Limits.Tests -c Release
```

Для упаковки под macOS на Mac или под Windows в PowerShell используйте команду своей платформы. Укажите свободный путь назначения.

```sh
xplat/scripts/package-macos.sh "$PWD/Лимиты.app" osx-arm64
```

```powershell
.\xplat\scripts\package-windows.ps1 -Destination "$PWD\Limits-win-x64.zip"
```

Режим `--fixture-usage <файл>` использует тестовый ответ Claude и требует явного `--telemetry-dir`. Для проверки чистого профиля задайте также отдельный `--config-dir`. Матрица CI собирает три архива, распаковывает каждый и запускает настоящее GUI-приложение с фикстурой. Она проверяет окно, значок, показ и скрытие, создание изображения и снимок контракта. [Workflow](../.github/workflows/limits-cross-platform.yml) · [Границы ручной и автоматической проверки](../docs/limits-widget-parity.md).

### Меню трея в Windows

Меню использует текущую тему виджета, включая системную. В Windows 10 версии 1903 и новее приложение на время показа меню выбирает светлую или тёмную палитру через недокументированные функции UxTheme (порядковые номера 135 и 136). После закрытия оно восстанавливает прежний режим. На старых версиях Windows или при отсутствии функций открывается стандартное светлое меню. Системные параметры пользователя сохраняются.

Перед импортом настроек завершите экземпляр Avalonia, использующий целевой профиль, через пункт «Завершить работу». При занятом профиле команда импорта возвращает код 2 и записывает причину в widget.log целевого профиля.
