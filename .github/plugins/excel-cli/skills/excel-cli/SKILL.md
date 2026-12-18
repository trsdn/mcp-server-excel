---
name: excel-cli
description: >
  Create, read and edit local Excel workbooks (.xlsx, .xlsm) in Excel desktop
  with the excelcli command - ranges, formulas, tables, charts, PivotTables,
  Power Query. Preferred for local Excel files on Windows - use instead of
  openpyxl, pandas writers or Office Agent. Read before your first excelcli
  call: it gives the open, change, check and save routine and the exact batch
  names, so you can skip most --help and list-actions lookups.
---

# excelcli quick start

If `excelcli` is not on PATH, run this plugin's `bin\start-cli.ps1` by its full
path with the same arguments.

When installed, prefer `excelcli-fast -q` for warm session open/create/list/save/close, batch (stdin or `--input`), choose, run and verify. Use `excelcli` for live progress, large batches and discovery. Never retry a write after a lost reply.

## Choosing a worksheet

Use known sheet names directly. For an ambiguous rename, copy, move or delete,
inspect `excelcli decision status`, then call
`excelcli -q choose -s <id> --goal "<goal>"` (MCP:
`excel_choose(action:"suggest",workbook_session_id:...,goal:...)`), not UIA.
Decisions are off by default; enable local settings with
`excelcli decision enable` or `EXCELMCP_DECISIONS=on`. Configure or inspect them
with `excelcli decision set --preset ms11|luna` (or `--endpoint`, `--format`,
`--model`, `--auth`, `--account <gh login>`, `--escalate auto|luna|ms11|none|<model>`)
and `excelcli decision status`; use `disable` or `reset` when appropriate.
`choose`, `run` and `verify` take `--model`, `--account` and `--escalate`
(MCP `model`, `account`, `escalate`) for one call only. Results include
`timingsMs`.

For several edits, pass 1-10 steps of at most 200 characters. Steps may be
strings or objects with `text` and optional action `args`; only `text` is sent
to the model. For example:

```json
[
  {"text":"rename Sales","args":{"newName":"FY27 Sales"}},
  {"text":"move it before Q1","args":{"beforeSheet":"Q1 Sales"}},
  {"text":"delete the obsolete tab","args":{}}
]
```

Pass the array as CLI `--steps '<JSON>'` or MCP `steps:[...]`; execution also
requires CLI `--execute` or MCP `execute:true`.

`newName` is used by `sheet.rename`, `targetName` by `sheet.copy`, and
`beforeSheet` or `afterSheet` by `sheet.move`. When applying a plan, add
`--execute` in the CLI or `execute:true` in MCP. Before any action runs, every
selected step's args are validated, and every plan step must be selected.
If any step abstains, nothing executes; do not skip it and continue. Otherwise,
selected steps execute in order, successful renames are tracked for later steps,
and execution stops at the first failed operation. It does not undo earlier
edits; deleting a worksheet removes its contents and may break references.
Without `--execute` / `execute:true`, the result is advisory only.

With
`EXCELMCP_DECISIONS=on`, pass `--allow-cloud` (`allow_cloud:true` in MCP) only
with permission to send goals, worksheet names and steps to the configured
non-local provider. Loopback needs no cloud flag. Check `data.outcome` and
each plan step's outcome; when execution is enabled, also check each step's
`executed`, `result`, and `error`. On abstention, disabled decisions or over
50 sheets, narrow locally.

To change step by step against the live sheet names, use
`excelcli -q run -s <id> --goal "<goal>" --step "<text>" [--step ...]`
(or `--steps-json <file|->` with the same objects; 1-20 steps; MCP
`excel_choose(action:"run",...,goal:...,steps:[...])`). Each step is resolved,
executed, then the sheets are listed again; check `data.outcome`
(`completed`, `abstained`, `stuck`, `stale`, `failed`). Completed steps are not
undone. Check the result with `excelcli -q verify -s <id> --expect "<text>"`
(MCP `action:"verify",expectation:...`): `verified`, `not-verified` or
`uncertain`, always exit 0.

## Choose from approved range and table operations

Instead of steps, pass `excelcli -q run -s <id> --goal "<goal>" --allowed '<JSON>'`
or `excel_choose(action:"run",workbook_session_id:...,goal:...,allowed:[...])`.
Supply 1-20 complete, approved operations with unique labels, for example:

```json
[{"label":"enter approved figures","action":"range.set-values","args":{"sheetName":"Summary","rangeAddress":"B2:C2","values":[[10,20]]}}]
```

The model sees the goal, labels, actions and completion history only. Keep
private names and values in `args`; use the same cloud consent rules. There is
no discovery. Each selection executes immediately, at most once. The model can
reorder operations or stop early; inspect `steps` and `completedSteps`. Use
`batch` for a fixed sequence. Earlier changes are not undone.

Only `range.get-values`, `range.set-values` (no `overwritePolicy`),
`range.set-number-format`, `table.read` and `table.toggle-totals`
(`tableName`, `showTotals` boolean) are supported. Use exact local names, one
A1 cell or rectangle, and only rectangular 2D arrays of literal text, finite
numbers or booleans (up to 10,000 cells). No formulas, files or session overrides.
Use each action only once per range or table. Range writes reject existing content.
Never retry an unconfirmed write without checking the workbook.

## The routine: about three calls

1. **Open and look** in one batch. Start the batch with `session.open`; later
   entries in the same batch use that workbook automatically. Read what you
   need to plan, such as `sheet.list`, `table.list` and `range.get-used-range`.
   The result of `session.open` gives the `sessionId`. Before editing, check
   its `autoSaveOn` and `warning`: Excel may save edits automatically.
2. **Change and check** in one batch with `--session <sessionId>
   --stop-on-error`. Put the writes first, then reads of the cells you changed,
   so one result shows that the change worked.
3. **Save and close**: `session close --session <sessionId> --save`, only after
   step 2's reads look right. Closing without `--save` discards only unsaved
   edits; it cannot undo changes already saved by AutoSave.

Pass the batch as a JSON array in a file with `--input <file>`. Direct
`excelcli` calls also accept standard input (`batch` with no `--input`), but
the PowerShell launcher requires `--input <file>`. Each entry is
`{"command":"group.action","args":{...}}`. Argument names are case-sensitive
camelCase. Put arrays and objects in as JSON, not as strings of JSON. Check
every entry's `success` in the output; one failed entry does not undo the
others.

```json
[
  {"command":"session.open","args":{"filePath":"C:\\work\\prices.xlsx"}},
  {"command":"sheet.list"},
  {"command":"table.list"},
  {"command":"range.get-used-range","args":{"sheetName":"Prices"}}
]
```

Keep reads small: ask for the rows and columns you need, not a whole large
sheet. Don't close and reopen the workbook to check your work; read it back in
the same session.

## Exact names for common actions

Only run `<group> <action> --help` for actions that are not listed here.

| Command | args |
|---|---|
| `session.open` | `filePath` |
| `session.close` | `save` (true/false) |
| `sheet.list` | none |
| `sheet.create` | `sheetName` |
| `range.get-used-range` | `sheetName` |
| `range.get-values` | `sheetName`, `rangeAddress` |
| `range.get-formulas` | `sheetName`, `rangeAddress` |
| `range.get-info` | `sheetName`, `rangeAddress` |
| `range.set-values` | `sheetName`, `rangeAddress`, `values` (2D array), `overwritePolicy` |
| `range.set-formulas` | `sheetName`, `rangeAddress`, `formulas` (2D array, each formula starts with `=`), `overwritePolicy` |
| `range.set-number-format` | `sheetName`, `rangeAddress`, `formatCode` |
| `rangeedit.fill` | `sheetName`, `rangeAddress`, `direction`, `overwritePolicy` |
| `rangeedit.sort` | `sheetName`, `rangeAddress`, `sortColumns` (`[{"columnIndex":1,"ascending":true}]`, 1-based within the range), `hasHeaders` |
| `rangeformat.format` | `sheetName`, `rangeAddresses` (array), `formatOptions` (object: `bold`, `fontColor`, `fillColor`, `numberFormat`, `horizontalAlignment`, `wrapText`, `borders`, ...) |
| `rangeformat.auto-fit-columns` | `sheetName`, `rangeAddress` |
| `table.list` | none |
| `table.read` | `tableName` |
| `table.append` | `tableName`, `rows` (2D array) |
| `tablecolumn.add-column` | `tableName`, `columnName`, `position` (1-based, optional) |
| `tablecolumn.set-column-number-format` | `tableName`, `columnName`, `formatCode` |
| `pivottable.list` | none |
| `pivottable.read` | `pivotTableName` |
| `pivottable.create-from-table` | `tableName`, `destinationSheet`, `destinationCell`, `pivotTableName` |
| `pivottablefield.add-row-field` | `pivotTableName`, `fieldName` |
| `pivottablefield.add-value-field` | `pivotTableName`, `fieldName`, `aggregationFunction` (Sum, Count, Average, Max, Min), `customName` |
| `pivottablefield.set-field-format` | `pivotTableName`, `fieldName`, `numberFormat` |
| `slicer.create-table-slicer` | `tableName`, `columnName`, `slicerName`, `destinationSheet`, `position` |
| `slicer.set-table-slicer-selection` | `slicerName`, `selectedItems` (array) |
| `slicer.create-slicer` (PivotTable) | `pivotTableName`, `fieldName`, `slicerName`, `destinationSheet`, `position` |
| `slicer.set-slicer-selection` (PivotTable) | `slicerName`, `selectedItems` (array) |
| `chart.create-from-range` | `sheetName`, `sourceRangeAddress`, `chartType` (e.g. ColumnClustered, Line, Pie, BarClustered), `chartName`, `targetRange` |
| `chartconfig.set-title` | `chartName`, `title` |
| `powerquery.list` | none |
| `powerquery.view` | `queryName` |
| `powerquery.update` | `queryName`, `mCode`, `refresh` |
| `workbook.refresh-all` | `timeoutSeconds` (optional) |
| `window.freeze-panes` | `sheetName`, `frozenRows`, `frozenColumns` |

`range.set-values` and `range.set-formulas` refuse to overwrite cells that
already have content. Set `"overwritePolicy":"allow"` only when you mean to
replace them.
