# PoC-Embedding — Local semantic search benchmark

> Phase 2 · 2026-12-16 · Windows 11 x64 (`10.0.26200`) · Intel Core 5 120U (10 cores / 12 logical processors, AVX2) · .NET **11.0.1** · `Microsoft.Data.Sqlite` **11.0.1** · `sqlite-vec` **v0.1.9**
> Harness: [`tools/poc/PoC.Embedding`](../../tools/poc/PoC.Embedding) (not shipped) · Synthetic dataset: [`corpus.json`](../../tools/poc/PoC.Embedding/data/corpus.json) (210 items), [`queries.json`](../../tools/poc/PoC.Embedding/data/queries.json) (72 labeled queries) · Raw output: [`memory/results.json`](memory/results.json)
>
> **Status: COMPLETED.** Recommendations:
> 1. **Keep FTS5 + `VietFold` as the zero-download default** (D22 unchanged). It achieves **100% Recall@5** on accented Vietnamese, unaccented Vietnamese (`đ→d`), English, and mixed VI/EN queries with 0 MB extra binary/disk/RAM cost.
> 2. **Keep Model2Vec `potion-multilingual-128M` F32 as the opt-in local model** for now. Per-row symmetric INT8 matches F32 retrieval quality identically (**76.4% Recall@5 / 0.724 MRR** hybrid RRF) and cuts on-disk size by 72% (531.0 MB → 148.7 MB), **but** saves zero RAM (vocab dominates at ~109 MB private) and upstream publishes no official INT8 artifact. Local post-download quantization to INT8 remains a clean optional future optimization if disk usage becomes a user concern.
> 3. **Do NOT add `intfloat/multilingual-e5-small` (ONNX) to `kanban-shift.exe`.** It breaches the **130 MB single-file exe budget** (+20.6 MB `onnxruntime.dll` on a 112.0 MB baseline → ~134 MB), violates both **peak and post-unload RAM budgets** (351 MB peak / 172 MB post-unload private vs 100 MB idle private budget), runs 5–30× slower on CPU, and scores **lower than FTS5 alone** on mixed Vietnamese/English retrieval (**65.3% vs 72.2% Recall@5**) due to strong same-language cosine anisotropy. Users who want E5 or larger transformers can already point the existing OpenAI-compatible loopback setting at local Ollama or LM Studio.

---

## Current production design

The opt-in local download uses [MinishLab potion-multilingual-128M](https://huggingface.co/minishlab/potion-multilingual-128M/tree/73908c3438cf03b6a01bcb9611d62b23d0726f08) (MIT) with pinned SHA-256 verification on both files (`tokenizer.json` + `model.safetensors`, totaling 530,977,691 bytes). No AI provider or account is needed.

- Production `PotionModel` loads the 500,353-entry Unigram vocabulary into RAM, reads selected 256-dim F32 rows on demand from `model.safetensors`, mean-pools up to 512 tokens, L2-normalizes, and drops the model reference after 60 seconds idle.
- A query indexes at most 16 missing or changed verified entries, queries `sqlite-vec` (`vec_distance_cosine(v.embedding, @data) < 0.68 ORDER BY ... LIMIT 20`), and fuses lexical FTS5 + `VietFold` results with vector hits via Reciprocal Rank Fusion (`1 / (61 + zeroBasedIndex)`).
- Keyword search (`FTS5 + VietFold`) remains the default, works offline before installation, and serves as the silent fallback if vector lookup fails. The optional OpenAI-compatible endpoint receives queries and verified entries only when explicitly configured for that project, and never triggers automatically.
- The C# test (`VectorTest`) verifies four token sequences against the Python `tokenizers` reference (Vietnamese, unaccented Vietnamese, punctuation, and paths). Normalization uses NFKC and ASCII punctuation isolation; exact equivalence with the exported precompiled character map for every language has not been established.
- All memory verification and duplicate merge decisions remain manual.

---

## Licenses & dependencies verified before benchmarking

All models and runtimes were verified for Apache-2.0 compatibility (D19) prior to download. Model weights are downloaded strictly into an external cache directory (`%LOCALAPPDATA%\KanbanShift\poc-cache\`) and are never committed to Git.

| Component | Version / Revision | License | Scope | Notes |
|---|---|---|---|---|
| `minishlab/potion-multilingual-128M` | `73908c3438cf03b6a01bcb9611d62b23d0726f08` | MIT | Product (opt-in download) | Already in `THIRD_PARTY_NOTICES.md`. Upstream ships F32 only (`model.safetensors` + `tokenizer.json`, 531.0 MB). |
| `intfloat/multilingual-e5-small` | `614241f622f53c4eeff9890bdc4f31cfecc418b3` | MIT | **PoC only** | Official ONNX exports: `onnx/model_qint8_avx512_vnni.onnx` (118.3 MB), `onnx/model.onnx` (470.3 MB), `onnx/sentencepiece.bpe.model` (5.1 MB). |
| `Microsoft.ML.OnnxRuntime` & `.Managed` | `1.32.0` | MIT (`LICENSE` file) | **PoC only** | Pinned in `Directory.Packages.props` for `PoC.Embedding` only; **not** referenced by `src/KanbanShift`. `runtimes/win-x64/native/onnxruntime.dll` is **20,602,168 bytes (20.6 MB)**. |
| `Microsoft.ML.Tokenizers` | `3.0.0` | MIT (SPDX) | **PoC only** | Pinned in `Directory.Packages.props` for `PoC.Embedding` only; loads `sentencepiece.bpe.model`. |
| `sqlite-vec-windows-x64` (`vec0.dll`) | `0.1.9` | MIT OR Apache-2.0 | Product & PoC | SHA-256 verified (`FCF98662…6476E6`), loaded per connection with immediate `EnableExtensions(false)`. |

---

## How to reproduce

### 1. Full multi-model benchmark (`PoC.Embedding`)

Prerequisite: run `npm ci` once in `web/` so `web/node_modules/sqlite-vec-windows-x64/vec0.dll` exists.

```powershell
$env:CI = "true"
dotnet build tools/poc/PoC.Embedding/PoC.Embedding.csproj -c Release
dotnet run --project tools/poc/PoC.Embedding/PoC.Embedding.csproj -c Release --no-build -- --out docs/poc/memory/results.json
```

Notes:
- Models are automatically downloaded with SHA-256 verification to `%LOCALAPPDATA%\KanbanShift\poc-cache\` (override with `--cache-dir <path>`). Nothing is downloaded into the repository.
- Each model runs in a **fresh isolated child worker process** (`--worker <model-id>`) so native heaps and GC segments from one model never contaminate another model's peak or post-unload RAM measurements.
- `potion-f32` links directly against production [`PotionModel.cs`](../../src/KanbanShift/Modules/Memory/PotionModel.cs) and [`VietFold.cs`](../../src/KanbanShift/Infrastructure/Text/VietFold.cs). `potion-int8` quantizes `model.safetensors` locally in the cache folder to per-row symmetric INT8 (`float scale + sbyte[256]`, 260 bytes/row) and streams rows on demand with SHA-256 verification on load.
- `e5-small-int8` and `e5-small-f32` apply official E5 prefixes (`"passage: "` / `"query: "`), masked mean pooling, and L2 normalization. `SentencePieceTokenizer` on `sentencepiece.bpe.model` (+1 XLM-R offset) was cross-checked against HuggingFace `onnx/tokenizer.json` on 4/4 multilingual probes (and against Python `tokenizers` + `onnxruntime` on cross-language queries).

### 2. Replay the pinned C# production `VectorTest`

```powershell
$env:KANBANSHIFT_POTION_TEST = "$env:LOCALAPPDATA\KanbanShift\poc-cache\potion-multilingual-128M\73908c3438cf03b6a01bcb9611d62b23d0726f08"
dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*VectorTest.*"
```

No model weights are committed or downloaded by CI.

---

## Synthetic dataset

Zero real Jira data or personal content. Stored as JSON under [`tools/poc/PoC.Embedding/data/`](../../tools/poc/PoC.Embedding/data/):

- **210 memory items** (`corpus.json`) spanning 14 engineering domains (auth, orders, payments, database, search, caching, jobs, security, processes, git, frontend, testing, notifications, files) — 15 items per domain with near-miss distractors:
  - 70 English (`en`), 70 accented Vietnamese (`vi`), 70 mixed Vietnamese/English technical (`mixed`).
- **72 labeled queries** (`queries.json`), 12 per category:
  - `vi_accented`: Vietnamese with full diacritics
  - `vi_unaccented`: Vietnamese without diacritics, including `đ→d` terms (`dang nhap`, `don hang`, `dong bo`, `doi soat`, `duong dan`)
  - `en`: English technical queries
  - `mixed_vi_en`: Mixed Vietnamese/English developer queries (both accented and unaccented)
  - `paraphrase`: Low-lexical-overlap conceptual paraphrases (4 EN, 4 VI, 4 mixed)
  - `cross_lang`: Pure cross-language queries (6 English queries targeting Vietnamese-only memories; 6 Vietnamese queries targeting English-only memories)

---

## Benchmark results

All numbers below come from [`docs/poc/memory/results.json`](memory/results.json) (SQLite FTS5 + `VietFold` + `sqlite-vec v0.1.9`, exact production RRF `1 / (61 + i)`).

### 1. Overall retrieval quality (210 memories, 72 queries)

| Mode | Recall@3 | Recall@5 | MRR |
|---|---:|---:|---:|
| **FTS5 + VietFold** (current default) | 70.8% | 72.2% | 0.698 |
| `potion-f32` — Vector (`< 0.68` prod) | 64.6% | 67.4% | 0.636 |
| `potion-f32` — Vector (top-20, no cutoff) | 68.8% | 72.2% | 0.669 |
| **`potion-f32` — Hybrid RRF (`< 0.68` prod)** | **73.6%** | **76.4%** | **0.724** |
| `potion-f32` — Hybrid RRF (top-20, no cutoff) | 71.5% | 72.2% | 0.679 |
| `potion-int8` — Vector (`< 0.68` prod) | 64.6% | 67.4% | 0.635 |
| `potion-int8` — Vector (top-20, no cutoff) | 68.8% | 72.2% | 0.676 |
| **`potion-int8` — Hybrid RRF (`< 0.68` prod)** | **73.6%** | **76.4%** | **0.724** |
| `potion-int8` — Hybrid RRF (top-20, no cutoff) | 71.5% | 72.2% | 0.679 |
| `e5-small-int8` — Vector (`< 0.68` prod) | 61.8% | 62.5% | 0.606 |
| `e5-small-int8` — Hybrid RRF (`< 0.68` prod) | 65.3% | 65.3% | 0.635 |
| `e5-small-f32` — Vector (`< 0.68` prod) | 60.4% | 60.4% | 0.605 |
| `e5-small-f32` — Hybrid RRF (`< 0.68` prod) | 65.3% | 66.7% | 0.626 |

### 2. Per-category breakdown — Recall@5 / MRR (production `< 0.68` threshold)

| Mode | `vi_accented` | `vi_unaccented` | `en` | `mixed_vi_en` | `paraphrase` | `cross_lang` |
|---|---:|---:|---:|---:|---:|---:|
| **FTS5 + VietFold** | 100% / 1.00 | 100% / 0.96 | 100% / 0.96 | 100% / 1.00 | 25% / 0.23 | 8% / 0.05 |
| `potion-f32` Vector | 100% / 1.00 | 25% / 0.25 | 100% / 0.96 | 96% / 0.96 | 33% / 0.32 | **50% / 0.33** |
| **`potion-f32` Hybrid RRF** | 100% / 1.00 | 100% / 0.96 | 100% / 0.96 | 100% / 1.00 | **42% / 0.33** | **17% / 0.10** |
| `potion-int8` Vector | 100% / 1.00 | 25% / 0.25 | 100% / 0.96 | 96% / 0.96 | 33% / 0.32 | **50% / 0.33** |
| **`potion-int8` Hybrid RRF** | 100% / 1.00 | 100% / 0.96 | 100% / 0.96 | 100% / 1.00 | **42% / 0.33** | **17% / 0.10** |
| `e5-small-int8` Vector | 100% / 1.00 | 42% / 0.35 | 100% / 1.00 | 100% / 1.00 | 33% / 0.28 | 0% / 0.01 |
| `e5-small-int8` Hybrid RRF | 100% / 1.00 | **58% / 0.63** | 100% / 0.96 | 100% / 1.00 | 33% / 0.21 | 0% / 0.01 |
| `e5-small-f32` Vector | 100% / 1.00 | 29% / 0.37 | 100% / 1.00 | 100% / 1.00 | 33% / 0.25 | 0% / 0.01 |
| `e5-small-f32` Hybrid RRF | 100% / 1.00 | **67% / 0.50** | 100% / 1.00 | 100% / 1.00 | 33% / 0.25 | 0% / 0.01 |

### 3. Cosine distance distribution (vs production `0.68` threshold)

| Model | Relevant median | Relevant p90 | Relevant max | Top-irrelevant median | Relevant `< 0.68` |
|---|---:|---:|---:|---:|---:|
| `potion-f32` | 0.4835 | 0.7915 | 0.9364 | 0.5041 | 80.8% |
| `potion-int8` | 0.4834 | 0.7927 | 0.9371 | 0.5047 | 80.8% |
| `e5-small-int8` | 0.1311 | 0.2110 | 0.2605 | 0.1485 | 100.0% |
| `e5-small-f32` | 0.1315 | 0.2095 | 0.2450 | 0.1482 | 100.0% |

### 4. Latency, disk size, and isolated-process RAM

Measured in a separate child worker process per model (baseline before model load: ~10.5 MB private / ~34.2 MB working set). Memory values in MiB (`bytes / 1024²`); disk sizes in decimal MB (`bytes / 10⁶`) matching `EmbeddingSettings.tsx`.

| Model | Dims | Disk size | Load (ms) | Item mean / p50 / p95 (ms) | Query mean / p50 / p95 (ms) | After-load Priv / WS (MiB) | Peak Priv / WS (MiB) | Post-unload Priv / WS (MiB) |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `potion-f32` | 256 | 531.0 MB (530,977,691 B) | 2,715 | 6.25 / 5.58 / 11.16 | 0.85 / 0.77 / 1.67 | 104.5 / 119.4 | **108.4 / 124.8** | 67.5 / 85.8 |
| `potion-int8` | 256 | 148.7 MB (148,707,927 B) | 1,982 | 6.91 / 6.20 / 13.20 | 1.13 / 0.88 / 2.70 | 105.9 / 120.8 | **110.3 / 126.6** | 69.6 / 88.4 |
| `e5-small-int8` | 384 | 123.4 MB (123,415,875 B) | 4,314 | 32.81 / 29.71 / 69.25 | 35.63 / 23.12 / 100.41 | 220.0 / 257.1 | **351.3 / 361.1** | **171.9 / 187.5** |
| `e5-small-f32` | 384 | 475.3 MB (475,337,561 B) | 8,541 | 106.52 / 86.05 / 246.79 | 25.57 / 24.42 / 54.35 | 549.1 / 583.3 | **1,092.2 / 947.1** | **140.1 / 160.5** |

*(Note: under lighter background CPU load on the same machine, `potion-f32` averaged 4.38 ms/item & 0.66 ms/query, `e5-small-int8` averaged 13.4–24.6 ms/item & 7.6–25.5 ms/query, and `e5-small-f32` averaged 23.3–30.8 ms/item & 11.8–20.3 ms/query; peak RAM was stable within ±2 MiB across all runs.)*

---

## Comparison against the performance budget

From [`docs/release/performance.md`](../release/performance.md) (`0.1.0-rc.1` baseline):

| Budget measure | Limit | Current app baseline (`none`) | + Model2Vec F32 (opt-in) | + Model2Vec INT8 (opt-in) | + E5-small INT8 (ONNX) |
|---|---:|---:|---:|---:|---:|
| Exe size | **≤ 130 MB** | 112.0 MB | **112.0 MB** (+0 MB) ✅ | **112.0 MB** (+0 MB) ✅ | **~134 MB** (+20.6 MB `onnxruntime.dll` + managed) ❌ |
| Idle working set | **≤ 150 MB** | 73.4 MB | ~73 MB (never loaded) / ~120–130 MB after 60s unload ✅ | ~73 MB / ~122–132 MB after 60s unload ✅ | **~226 MB** even after session dispose (native ORT arenas retained) ❌ |
| Idle private bytes | **≤ 100 MB** | 27.1 MB | ~27 MB (never loaded) / ~84 MB after unload ✅ | ~27 MB / ~86 MB after unload ✅ | **~189 MB** even after session dispose ❌ |
| Active indexing peak (est. in host) | — | 73.4 MB WS / 27.1 MB priv | ~164 MB WS / ~125 MB priv (drops after 60s idle) | ~166 MB WS / ~127 MB priv (drops after 60s idle) | **~400 MB WS / ~368 MB priv** (F32: **~1.1 GB priv**) ❌ |

*(In-host estimates add each model's measured delta above the 10.5 MiB private / 34.2 MiB WS console baseline to the 27.1 MB private / 73.4 MB WS `kanban-shift.exe` baseline.)*

---

## Key findings & recommendations

### 1. Keep FTS5 + `VietFold` as the default (no behavior change)
`FTS5 + VietFold` hits **100% Recall@5** across `vi_accented`, `vi_unaccented`, `en`, and `mixed_vi_en` queries with zero download, zero extra RAM, and sub-millisecond latency. Unaccented Vietnamese (`đăng nhập` / `dang nhap`, `đồng bộ` / `dong bo`) is handled cleanly by `VietFold`, whereas all standalone embedding models score only 25–42% Recall@5 on unaccented Vietnamese.

### 2. Model2Vec F32 vs INT8 — Keep F32 for now
- **Quality:** Per-row symmetric INT8 produces effectively identical retrieval metrics to F32 across every category (`73.6%` R@3, `76.4%` R@5, `0.724` MRR in hybrid RRF; `0.4834` vs `0.4835` median cosine distance).
- **RAM:** Peak RAM is **identical** (~108 vs ~110 MiB private) because production `PotionModel` streams rows on demand from disk rather than loading the weight matrix into memory; RAM is dominated by the 500,353-entry Unigram vocabulary dictionary (~95 MiB).
- **Disk & supply chain:** INT8 saves **382.3 MB on disk** (531.0 MB → 148.7 MB) and speeds up cold reload SHA-256 verification (~2.0 s vs ~2.7 s), **but** upstream `minishlab/potion-multilingual-128M` does not publish a pre-quantized INT8 file — only F32 `model.safetensors` and F32 `onnx/model.onnx`.
- **Decision:** Keep F32 pinned directly to HuggingFace in production to avoid maintaining a third-party quantized mirror or adding install-time conversion complexity. If user disk space becomes a priority later, KanbanShift can quantize `model.safetensors` → `model.int8.bin` locally right after SHA-256 verification and delete the F32 file (zero retrieval loss, ~382 MB disk reclaimed, still zero external hosting).

### 3. Multilingual-E5-small ONNX — Do NOT add to product
Benchmark numbers decisively rule out shipping `intfloat/multilingual-e5-small` in `kanban-shift.exe`:
1. **Breaks the single-file exe budget (`≤ 130 MB`):** `Microsoft.ML.OnnxRuntime` 1.32.0 adds **20.6 MB** (`onnxruntime.dll`) plus managed assemblies to the 112.0 MB baseline (~134 MB), failing `tools/release/measure.ps1` for all users — even when embeddings are disabled.
2. **Violates RAM budgets both at peak and after unload:** Even the 118 MB INT8 ONNX model peaks at **351.3 MiB private / 361.1 MiB WS** standalone (F32 peaks at **1,092 MiB private**). Worse, after `InferenceSession.Dispose()` and forced compacting GC, native ONNX Runtime allocator arenas retain **171.9 MiB private / 187.5 MiB WS**, permanently breaching both the 100 MB idle private and 150 MB idle working set budgets until process restart.
3. **Worse retrieval than both FTS5 and Model2Vec on mixed-language corpora:**
   - **Same-language cosine anisotropy:** Although E5 ranks **10 of 12** cross-language targets **#1 within the target language** (verified identically in C# and Python `tokenizers` + `onnxruntime`), it clusters embeddings strongly by language: unrelated English passages score `0.81–0.85` against English queries while the exact Vietnamese match scores `0.77–0.82` (and vice versa `0.85–0.88` vs `0.80–0.84`), burying cross-language matches at overall ranks **9–145** (`0%` Recall@5 vs `50%` standalone for Model2Vec).
   - **Uncalibrated `< 0.68` cutoff poisons RRF on unaccented Vietnamese:** Because 100% of E5 cosine distances fall inside `[0.08, 0.26]`, every query returns 20 full vector candidates. On `vi_unaccented` (where E5 Vector gets 42% R@5), those 20 high-confidence-looking noisy hits dilute FTS5 + `VietFold` in RRF, dropping `vi_unaccented` Recall@5 from **100% → 58%** and overall Hybrid RRF Recall@5 from **72.2% (FTS5 alone) → 65.3%**.
4. **Latency & existing escape hatch:** E5 INT8 runs 5–30× slower per item/query than Model2Vec on AVX2 CPU. Users who specifically want transformer embeddings can already run them out-of-process (Ollama, LM Studio) via KanbanShift's existing loopback OpenAI-compatible embedding setting without impacting `kanban-shift.exe` size or RAM.

### 4. Observed Model2Vec optimization notes (deferred, non-blocking)
- **Cross-language RRF dilution:** Model2Vec standalone recovers **50% Recall@5** on `cross_lang`, while Hybrid RRF (`< 0.68`) drops to **17%** because FTS5 `OR` queries match shared English technical tokens (`order`, `refund`, `code`) across distractors that also appear in vector top-20, giving them a double RRF vote (`2 / (61 + r)`). Tuning RRF weights or adding a minimum lexical match ratio could recover more cross-language recall without changing models.
- **Cold reload SHA-256 overhead:** `PotionModel` re-hashes 531 MB on disk on every constructor wake-up after 60 s idle (~1–2 s of the load time). Production remains safe as-is, and caching the verified load or converting to INT8 locally are straightforward future options.
