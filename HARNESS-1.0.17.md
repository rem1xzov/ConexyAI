# Conexy Desktop 1.0.17 and server 6670b55

One paired run on the eight original fixtures using scripts/paired-eval.mjs, deepseek-flash, thinking disabled and 8192 maximum output tokens per call. Both agents received fresh projects and identical task text. Conexy time covers the agent run. OpenCode time includes CLI startup. Timings and model output vary across runs.

| Agent | Functional | Within edit budget | Seconds | Calls | Cached input | Fresh input | Output | Total | Weighted units |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Conexy | 8 | 8 | 99.72 | 70 | 392320 | 34801 | 12688 | 439809 | 93399 |
| OpenCode | 8 | 7 | 187.60 | 60 | 424704 | 54794 | 10899 | 490397 | 106884 |
| Experimental reviewer (discarded) | 8 | 7 | 115.00 | 91 | 602624 | 34366 | 14159 | 651149 | 103054 |

Weighted units use internal weights of 0.02 per cached input, 1 per fresh input and 4 per output token. Provider charges were not measured. The experimental row is a separate Conexy run with changed review instructions. It increased CLI usage and was excluded from deployment.

| Task | Conexy tokens | OpenCode tokens | Conexy output | OpenCode output | Conexy s | OpenCode s |
|---|---:|---:|---:|---:|---:|---:|
| fix-mean-bug | 22327 | 37658 | 322 | 535 | 7.22 | 17.59 |
| surgical-tax-rate | 29267 | 21763 | 606 | 409 | 8.38 | 14.43 |
| add-feature-multifile | 31323 | 49500 | 1093 | 1492 | 8.56 | 23.22 |
| build-inventory-cli | 236355 | 231181 | 7064 | 5319 | 40.62 | 56.40 |
| rename-across-files | 28689 | 30284 | 1265 | 800 | 8.75 | 15.19 |
| bug-from-symptom | 34129 | 45349 | 719 | 720 | 8.79 | 20.59 |
| preserve-crlf-tabs | 33852 | 28493 | 994 | 544 | 10.48 | 14.31 |
| follow-project-rules | 23867 | 46169 | 625 | 1080 | 6.92 | 25.87 |

Conexy used 10.3% fewer total tokens and 16.4% more output tokens. The CLI task accounted for 1,745 of the 1,789 extra output tokens. This sample measures the fixture assertions and edit limits only.
