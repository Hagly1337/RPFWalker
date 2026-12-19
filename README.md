![Главное окно RPF Walker со списком архивов GTA V](docs/showcase/rpf-walker.png)

# RPF Walker

Редактор архивов GTA V для Windows x64. Интерфейс написан на C# и WPF под .NET 10. Rust-движок выполняет операции с архивами, а CodeWalker поддерживает форматы игровых ресурсов и операции, которые требуют управляемого бэкенда.

## Скачать

**[Portable ZIP (AI + MCP v1.0.3-ai)](https://github.com/Hagly1337/RPFWalker/releases/download/v1.0.3-ai/RPF-Walker-AI-1.0.3-win-x64-Portable.zip)** · [Страница релиза v1.0.3-ai](https://github.com/Hagly1337/RPFWalker/releases/tag/v1.0.3-ai) · [Оригинальный RPFWalker](https://github.com/nightzgta/RPFWalker)

- **Portable** достаточно распаковать в отдельную папку и открыть `RPF Walker.exe`.
- Среда .NET входит в пакет. Укажите папку GTA V в настройках, чтобы просмотрщик загружал модели PED, анимации и обвесы из игры.

## AI, MCP и связка с Blender

В единый `RPF Walker.exe` встроен локальный MCP-сервер (**68 инструментов**, **7 Live Resources**, **9 Prompts**, `headless = false` — работает напрямую с живым GUI и 3D Model Viewer):
- **Streamable HTTP MCP**: `http://127.0.0.1:38451/mcp`
- **STDIO MCP**: `RPF Walker.exe --mcp` (подходит для Claude Code, Claude Desktop, Cursor, Gemini CLI и любых MCP-клиентов; режим `READ-ONLY` управляется только внутри приложения)
- **Model Workshop + Blender/Sollumz**: экспорт моделей GTA V в CodeWalker XML + `.obj` + `bpy`-скрипт, компиляция XML обратно в `.ydr`/`.yft`/`.ydd`/`.ybn`/`.ytd`, проверка лимитов GTA V и предпросмотр в 3D Model Viewer.
- **GTA V Weapons Catalog Skill**: встроенный справочник оружия (`gta_list_weapons`, ресурс `rpfwalker://catalog/weapons`, промпт `reskin_gtav_weapon` и скилл [skills/gta-weapons-catalog/SKILL.md](skills/gta-weapons-catalog/SKILL.md)) — маппинг русских/английских названий и сленга в `WEAPON_*` и `w_*` модели.

Инструкции по настройке:
- **[Подключение Blender, Sollumz и Blender MCP к RPF Walker](docs/BLENDER_MCP_SETUP.md)** — установка Blender + Sollumz, настройка `blender-mcp` (`uvx blender-mcp`) и готовые объединённые конфиги.
- **[Архитектура AI, MCP и Multi-Agent системы](docs/AI_MCP_ARCHITECTURE.md)** — карта модулей, матрица форматов, подключение MCP-клиентов.

## Возможности

- **Архивы RPF** · Вложенные архивы, поиск по мере ввода и метки шифрования OPEN, AES и NG.
- **Редактирование** · Импорт, извлечение и пакетные операции с откатом при сбое.
- **Просмотр ресурсов** · Модели YDD, YDR и YFT, текстуры YTD и анимации YCD.
- **Свойства файлов** · Размер, дата изменения и метаданные формата, в том числе вершины моделей и размеры текстур.
- **Частицы YPT** · Предпросмотр в 3D с переключателями отдельных эмиттеров.
- **Тюнинг автомобилей** · Выбор деталей, смена цвета кузова и анимация дверей, капота и багажника.
- **Восстановление архивов** · Archive Fix и поддерживаемые варианты ONYX средствами Rust.

## Сборка

Нужны .NET 10 SDK, Rust x64 MSVC, Visual Studio Build Tools с C++ и Windows SDK.

```bat
build.bat
```

Запустите `BUILD-WPF\RPF Walker.exe`. Сборка дистрибутивов описана в [инструкции выпуска](tools/release/README.md).

Основано на [CodeWalker](https://github.com/dexyfex/CodeWalker). [Лицензия MIT](LICENSE) · [Сторонние компоненты](NOTICE.md)
