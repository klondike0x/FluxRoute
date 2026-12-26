# 10 — Сборка, тесты, релиз

> **Навигация:** [AGENTS/README.md](README.md)  
> **Связанные файлы:** [11-GIT-COMMITS.md](11-GIT-COMMITS.md)

---

## 🛠️ Локально

```bash
# Восстановление
dotnet restore FluxRoute.slnx

# Сборка
dotnet build FluxRoute.slnx

# Тесты (ВСЕГДА перед коммитом)
dotnet test FluxRoute.slnx --verbosity normal

# Форматирование
dotnet format FluxRoute.slnx

# Публикация релиза
dotnet publish FluxRoute/FluxRoute.csproj \
    -c Release \
    -r win-x64 \
    --self-contained true \
    -p:PublishSingleFile=true \
    -o ./publish
```

---

## ⚙️ CI/CD (GitHub Actions)

Проверки `CI Build` можно запустить вручную через `workflow_dispatch`.

### Стабильный релиз

Этот порядок применяется ко всем стабильным релизам FluxRoute, включая версии на Rust.

1. Финализируйте журнал версии и дождитесь успешных проверок PR из `nightly` в `master`. Перед выпуском проверьте, что в настройках репозитория включены **Immutable releases**.
2. После слияния проверьте SHA итогового коммита в удалённой ветке `master`. GitHub должен показывать для него **Verified**.
3. Создайте на этом коммите аннотированный тег `vX.Y.Z`, подписанный релизным OpenPGP-ключом, и проверьте подпись перед отправкой. Версия тега должна совпадать с версией приложения.
4. Отправьте тег на GitHub. Релизный workflow в GitHub Actions собирает и тестирует артефакты, проверяет подпись тега, подписывает манифест SHA-256 и создаёт аттестации сборки.
5. Перед публикацией Actions отправляет установщик и Portable ZIP на VirusTotal и добавляет готовые отчёты с SHA-256 в описание релиза. Для этого в окружении GitHub Actions `release` нужен секрет `VT_API_KEY`. Оба отчёта должны быть готовы до публикации.
6. Проверьте опубликованный релиз. Автор публикации — `github-actions[bot]`, на странице есть отметка **Immutable**, тег и целевой коммит имеют **Verified**. Проверьте наличие файлов, контрольных сумм, подписи манифеста и двух отчётов VirusTotal. Для актуального стабильного релиза проверьте отметку **Latest**.

Действующий workflow описан в [release.yml](../.github/workflows/release.yml), порядок подготовки журнала — в [CHANGELOG.md](../changelog/CHANGELOG.md).

---

**Следующий файл:** [11-GIT-COMMITS.md](https://11-GIT-COMMITS.md)

