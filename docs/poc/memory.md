# Local semantic search

The opt-in download uses [MinishLab potion-multilingual-128M](https://huggingface.co/minishlab/potion-multilingual-128M/tree/73908c3438cf03b6a01bcb9611d62b23d0726f08) with SHA-256 checks on both files. The tokenizer and weights total 530,977,691 bytes. No AI provider or account is needed. The app reads the selected F32 rows on demand, pools up to 512 tokens, and drops the vocabulary after 60 seconds idle. A query indexes at most 16 missing or changed verified entries. Keyword search still works offline before installation and if vector search fails. The optional compatible API receives queries and verified entries only when configured for that project.

The C# test compares four token sequences against the Python tokenizers reference (Vietnamese, unaccented Vietnamese, punctuation and paths). Normalization uses NFKC and punctuation isolation. Exact equivalence with the exported precompiled character map for every language has not been established.

In a small cross-language check with eight paired queries and eight candidate texts, F32 mean pooling and simulated per-row INT8 both returned the expected nearest item in seven cases. The missed query “Cancel order” ranked cart addition over “Hủy đơn hàng”. These results are exploratory. Production keeps F32, and all merge and verification decisions remain manual. The multilingual E5 baseline, peak RAM and larger retrieval benchmarks remain open.

To replay the pinned C# model test set `KANBANSHIFT_POTION_TEST` to the directory containing the two verified files and run `dotnet test --solution kanban-shift.slnx -c Release -- --filter-method "*VectorTest.*"`. No model weights are committed or downloaded by CI.
