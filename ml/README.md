# ChGhost Universal Chess ONNX Pipeline

Автономный PyTorch-пайплайн для обучения классификатора клетки `64×64` на 33 открытых темах Lichess, пользовательских спрайтах и реальных скриншотах. Не изменяет C#-код ChGhost. Скрипты автоматически используют NVIDIA CUDA, а при её отсутствии — CPU.

## 1. Установка на Windows 11

Нужен 64-bit **Python 3.11**. В PowerShell перейдите из корня репозитория в `ml` (`cd ml`). Все команды ниже выполняются из этой папки. Каталог шрифтов можно указать через `CHGHOST_FONT_DIR`.

```powershell
py -3.11 -m venv .venv
.\.venv\Scripts\Activate.ps1
python -m pip install --upgrade pip
python -m pip install torch==2.7.1 --index-url https://download.pytorch.org/whl/cu126
python -m pip install -r requirements.txt
```

`resvg-py` — self-contained Rust wheel: GTK, Cairo и `cairosvg` не нужны. Для CPU-only установки можно пропустить отдельную команду PyTorch: `requirements.txt` установит совместимый wheel из PyPI.

Быстрая проверка всей цепочки без скачивания тем и без обучения:

```powershell
python selftest.py
```

Результаты и визуальный батч записываются в `runs\selftest\`. Экспорт всегда дополнительно проверяется через `onnxruntime` с `CPUExecutionProvider`.

## 2. Три команды полного обучения на GPU

После установки зависимостей:

```powershell
.\.venv\Scripts\python.exe fetch_themes.py
.\.venv\Scripts\python.exe train.py --epochs 30 --batch-size 256 --workers 8
.\.venv\Scripts\python.exe export_and_verify.py
```

Результат: `runs\pieces_64x64_universal.onnx`. Лучший и последний чекпоинты: `runs\best.pt`, `runs\last.pt`; метрики: `runs\metrics.jsonl`.

## 3. Темы и пользовательские спрайты

`fetch_themes.py` скачивает официальные наборы из `lichess-org/lila/public/piece` и растрирует их в `data\themes\<theme>\` как RGBA `128×128`. Для удалённых из текущего `master` открытых наборов `libra` и `monarchy` зафиксированы официальные коммиты того же репозитория. Каждый PNG проверяется на наличие содержимого и прозрачного фона.

Имена файлов — `wP.png wN.png wB.png wR.png wQ.png wK.png` и `bP.png bN.png bB.png bR.png bQ.png bK.png`. Префикс `w`/`b` обязателен: Windows считает `P.png` и `p.png` одним файлом.

Свои полные наборы можно положить без скачивания в:

```text
data\custom_sprites\<theme>\wP.png ... wK.png bP.png ... bK.png
```

По умолчанию `pixel`, `letter`, `shapes`, `spatial`, `monarchy` полностью исключены из train и образуют `val_unseen_themes`. Их можно изменить через `--unseen-themes`. Обучение останавливается, если train или unseen-набор пуст.

## 4. Добавление Discord/Chess.com и других реальных досок

1. Скопируйте изображения в `real_boards\`.
2. Создайте manifest по шаблону:

```powershell
Copy-Item real_boards\manifest.example.json real_boards\manifest.json
```

3. Заполните записи:

```json
{
  "image": "discord_window.png",
  "fen": "r1bqkbnr/pppp1ppp/2n5/4p3/2B1P3/5N2/PPPP1PPP/RNBQK2R w KQkq - 2 4",
  "bbox": [420, 180, 1140, 900],
  "flipped": false,
  "source": "discord"
}
```

- `fen`: полный FEN или только 8 рядов расстановки.
- `bbox`: `[x1,y1,x2,y2]`; не нужен, если изображение уже обрезано по доске.
- `flipped`: `true`, если чёрные снизу.
- `source`: произвольная метка источника.

Запуск:

```powershell
python extract_real_boards.py
python train.py --real-fraction 0.25
```

Тайлы сохраняются в `data\real_tiles\00_empty ... 12_bK`. Перед обучением откройте `data\real_previews\preview_*.png`: подписи вида `P a2` должны совпадать с фигурами и координатами. Доска целиком ресайзится в `512×512` (`BILINEAR`) и лишь затем режется на 64 тайла, как в ChGhost.

Real-валидация разделяется по целым исходным доскам (hash group), а не по случайным клеткам. Если доступна только одна доска, она используется для train/fine-tune, а честный `val_real` не создаётся.

## 5. Обучение и дообучение

Полезные параметры:

```powershell
python train.py --epochs 30 --batch-size 256 --train-samples 49152 --val-samples 4096 --real-fraction 0.25 --workers 8
```

Каждая эпоха логирует `train_loss`, `val_seen_acc`, ключевой `val_unseen_themes_acc`, `val_real_acc` при наличии, среднюю/минимальную softmax-уверенность. Confusion matrices и худшие классы сохраняются в `runs\`. Лучший чекпоинт выбирается только по unseen-theme accuracy.

Реальные изображения и `real_boards\manifest.json` исключены из git; в репозитории остаётся только `manifest.example.json`.

Продолжить прерванное обучение со всем состоянием optimizer/scheduler/AMP:

```powershell
python train.py --resume --epochs 40
```

Быстро дообучить веса на новом сайте (optimizer и scheduler создаются заново):

```powershell
python train.py --finetune --epochs 3 --train-samples 8192 --real-fraction 0.5
```

Для другого файла: `--resume runs\my_last.pt` или `--finetune runs\my_best.pt`. Оба режима проверяют порядок классов и требуют тот же `--unseen-themes`, чтобы новая метрика не сравнивалась с другим holdout. При `--resume --epochs 40` cosine `T_max` обновляется до 40. Fine-tune использует прежний best-score как baseline и не перезаписывает `best.pt`, если качество не улучшилось.

## 6. Экспорт и проверка реальных скриншотов

```powershell
python export_and_verify.py
python export_and_verify.py --real-manifest real_boards\manifest.json
```

Smoke-test выводит предсказанный и ожидаемый FEN, `meanConfidence`, `minConfidence`, `square_accuracy` для каждой записи. Отчёт экспорта: `runs\export_report.json`.

Проверки экспорта:

- `onnx.checker.check_model` и opset 17;
- ровно один файл, без внешних initializer/`.onnx.data`;
- `input`: float32 `[batch,3,64,64]`, символический dynamic batch;
- `logits`: float32 `[batch,13]`, сырые logits, никакого Softmax;
- max abs diff PyTorch/ONNX `<1e-4` на batch 1, 4, 64;
- медианная CPU-латентность batch 1/4/64 по 50 прогонам после warmup.

## 7. Контракт и структура

Классы строго: `0='1'`, затем `P N B R Q K p n b r q k`. Пиксели переводятся из RGB HWC в RGB NCHW и нормализуются как `(pixel - 127.5) / 127.5`.

```text
ml/
  chess.py                 # классы, FEN, нарезка и нормализация ChGhost
  fetch_themes.py          # 33 темы, resvg-py, alpha self-check
  extract_real_boards.py   # manifest → тайлы + визуальные previews
  dataset.py               # domain randomization, unseen split, real mixing
  model.py                 # UniversalChessPieceNet (~1.02M параметров)
  train.py                 # AdamW + cosine + CUDA AMP + checkpoints
  export_and_verify.py     # strict ONNX contract + parity + latency + smoke
  selftest.py              # автономный end-to-end dry-run
  real_boards/manifest.example.json
  tests/                   # unit/integration regression tests
  DESIGN.md
  IMPLEMENTATION_PLAN.md
```

Синтетика рендерит область 3×3, поэтому соседние фигуры действительно заходят за края центральной клетки. Применяются темы/градиенты/дерево/шум, last-move/check/move-dot/capture-ring/coordinate/arrow effects, сдвиги, масштаб, вертикальное сжатие и наклон, отражения, тени, цветовые сдвиги, downscale `36..160`, JPEG/WebP 55–95, blur и sharpen. Эффекты применяются и к пустым клеткам.

Все тесты:

```powershell
python -m pytest tests -q
python -m compileall -q . -x "\\.venv\\"
```
