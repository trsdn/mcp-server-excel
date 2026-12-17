---
"excelmcp": minor
---

Add `excelcli run` / `excel_choose` action `run` to resolve and execute worksheet steps one at a time, and `excelcli verify` / action `verify` to check an expectation against the worksheet names. `choose`, `run` and `verify` accept per-call `--model`, `--account` and `--escalate` overrides and report `timingsMs`; `decision set` gains `--preset ms11|luna` and `--account`, and prints its usage without saving when no option is given. Worksheet actions are sent to the decision model with short descriptions.
