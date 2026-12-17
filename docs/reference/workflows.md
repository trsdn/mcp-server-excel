# Choosing an Excel workflow

These are alternatives, not steps to run on every workbook. Read only the
guide needed for an unresolved decision.

| Need | Surface |
|------|---------|
| Existing cell values or formulas | [Ranges](range.md); no query/model setup |
| Direct CSV or legacy HTML import | [QueryTables](querytable.md) |
| Modern imports or stored transformations | [Power Query](powerquery.md) |
| Aggregation over loaded model data | [Data Model/DAX](datamodel.md) |
| Cross-table filtering | [Model relationships](datamodel.md); load tables first |
| Interactive summary | [PivotTables](pivottable.md); model setup only when needed |
| A chart following PivotTable fields/filters | [Live PivotCharts](chart.md), not a chart of displayed cells |
| Requested report layout | [Optional formatting](report-formatting.md) |

## Suggest a worksheet action

`excelcli choose -s <SESSION> --goal "<goal>"` and MCP `excel_choose`
suggest a worksheet and supported action. They read the current worksheet names
through the session's `sheet.list` operation and consider up to 50 names.
Workbooks with more than 50 worksheets fail clearly without a partial decision.
Decisions are disabled by default; enable the local setting with
`excelcli decision enable` or `EXCELMCP_DECISIONS=on`. Inspect, disable, reset,
or configure settings with `excelcli decision status|disable|reset|set`.
`decision set` accepts `--preset ms11|luna`, `--endpoint`, `--format`,
`--model`, `--auth`, `--account <gh login>`, and
`--escalate auto|luna|ms11|none|<model>`; without options it prints its usage
and saves nothing. `decision status` reports the effective JSON configuration.
`choose`, `run` and `verify` also accept `--model`, `--account` and
`--escalate` (MCP `model`, `account`, `escalate`) for that call only.
`--allow-cloud` / `allow_cloud:true` additionally permits configured cloud
inference; local configuration and provider authentication use
`EXCELMCP_DECISION_ENDPOINT`, `EXCELMCP_DECISION_MODEL`,
`EXCELMCP_DECISION_FORMAT` (`systemone` or `decisions`), and
`EXCELMCP_DECISION_AUTH` (`gh`, `none`, or `env:VAR`). Both entry points
support a confidence `--threshold` / `threshold` from 0.5 to 1 (default 0.75).
For one decision, the result contains the outcome, target, action, confidence
values, model, decision duration, escalation status, token counts and
`timingsMs` (`collect`, `decide`, `execute` when executing, `total`);
`abstained` means no suggestion met the threshold.

For several edits, pass 1-10 steps of at most 200 characters, then use
`--execute` (CLI) or `execute:true` (MCP) to apply selected steps in order.
Steps may be strings or objects with a `text` and optional `args`; only `text`
is sent to the model. For example:

```json
[
  {"text":"rename the sales sheet","args":{"newName":"FY27 Sales"}},
  {"text":"move it before Q1","args":{"beforeSheet":"Q1 Sales"}},
  {"text":"delete the obsolete tab","args":{}}
]
```

Pass the array as CLI `--steps '<JSON>'` or MCP `steps:[...]`; execution also
requires CLI `--execute` or MCP `execute:true`.

`newName` is the `sheet.rename` argument; `targetName` is required for
`sheet.copy`; `beforeSheet` or `afterSheet` positions `sheet.move`. Step targets
are chosen against the sheet names before execution, but successful renames are
tracked so later steps that target or position relative to that sheet use its
new name. Before any action runs, every selected step's arguments are validated.
Execution requires every step to be selected; if any step abstains, no actions
run and the result reports the unresolved step. Once execution begins, it stops
at the first failed operation, reports each step's `executed`, `result`, and
`error`, and does not undo earlier edits. Deleting a worksheet removes its
contents and may break references.

## Run steps and verify the result

`excelcli run -s <SESSION> --goal "<goal>" --step "<text>" [--step ...]`
(MCP `excel_choose` action `run` with `goal` and `steps`) resolves one step at a
time against the current worksheet names, executes it like `choose --execute`,
then lists the worksheets again for the next step. Pass 1-20 steps in total:
repeat `--step`, and/or add `--steps-json <file|->` with the same strings or
`{text,args}` objects as `choose`. The result reports `outcome` (`completed`,
`abstained`, `stuck`, `stale` or `failed`), each step's target, action and
result, `completedSteps`, escalations, tokens and `timingsMs`. Completed steps
are not undone; only `failed` makes the call fail.

### Choose from approved range and table operations

Use `excelcli run -s <SESSION> --goal "<goal>" --allowed '<JSON>'` or
`excel_choose(action:"run",workbook_session_id:...,goal:...,allowed:[...])`
instead of `--step`, `--steps-json` or MCP `steps`. Pass 1-20 complete
operations with unique labels of 1-200 characters. For example:

```json
[
  {"label":"enter the approved figures","action":"range.set-values","args":{"sheetName":"Summary","rangeAddress":"B2:C2","values":[[10,20]]}},
  {"label":"show totals on the orders table","action":"table.toggle-totals","args":{"tableName":"Orders","showTotals":true}}
]
```

The model chooses the next complete operation, not individual targets or
arguments. It may choose a subset and reorder it. Each selection executes
immediately, at most once, in the supplied session. No targets are discovered.
Check `steps`, `completedSteps` and `outcome`: `completed` can mean the model
stopped early. A failure or abstention stops the run without undoing edits.
Use `batch` instead when every operation must run in a fixed order.

Keep the goal and labels safe to share: the decision provider sees them, the
action names and completion history, not `args`, session IDs or results.
The same settings, confidence threshold and cloud consent apply. All entries
are validated locally before inference. Only these exact nested keys are allowed:

| `action` | `args` |
| --- | --- |
| `range.get-values` | `sheetName`, `rangeAddress` |
| `range.set-values` | `sheetName`, `rangeAddress`, `values` matching the rectangle |
| `range.set-number-format` | `sheetName`, `rangeAddress`, `formatCode` (1-255 printable characters) |
| `table.read` | `tableName` |
| `table.toggle-totals` | `tableName`, `showTotals` (boolean) |

Use each action only once per target (case and absolute cell markers do not distinguish targets).
Use an exact local worksheet name and one unqualified A1 cell or rectangle,
or a table name beginning with a letter or underscore and containing only
letters, digits, underscores and dots. Ranges and inline matrices are limited
to 10,000 cells. `values` must be a nonempty rectangular 2D array of
finite numbers, booleans or literal text; no nulls, formulas, file inputs or
text starting with `=`, `+`, `-` or `@` after whitespace. `range.set-values`
rejects occupied destinations. Excel checks target existence at execution.
If a write cannot be confirmed (`partialState.outcome` is `unknown`), inspect the
workbook before retrying. Table appends are not eligible for reordering.

### Verify worksheet names

`excelcli verify -s <SESSION> --expect "<text>"` (MCP action `verify` with
`expectation`) checks at most 500 characters against the current worksheet
names and returns `verified`, `not-verified` or `uncertain` with the
probability and `timingsMs {collect, decide, total}`; every outcome exits 0.

## CLI batch jobs

Both entry points can run a known sequence in one call: MCP uses `batch`
with action `run`; CLI uses `excelcli batch`. Commands run one at a time,
not all-or-nothing. Batches do not roll back after failure; individual commands
can save or discard edits.
The CLI batch reuses its local data named-pipe connection and JSON-RPC proxy for
sequential commands. Control endpoint requests and other CLI commands retain
their per-call connections. A timed-out, cancelled, or disconnected request is
not replayed.

Timeouts, cancellation, and reported unknown completion always stop later
commands, even when continuing after ordinary errors is enabled. Excel work
may still be running; inspect the affected session before sending more work.
Use individual commands when the next step needs inspection.

### MCP batch

Call `batch` with the same command entries as the CLI. Top-level MCP inputs
are `commands`, optional `workbook_session_id`, and `stop_on_error` (default
false). Nested entries retain CLI batch names: `command`, `sessionId`, and
`args`, with camelCase argument keys rather than MCP snake_case inputs.
Only commands exposed by MCP tools are accepted; service lifecycle commands
and nested batches are rejected.
Each tool's action description supplies its batch command pattern, for example
`worksheetstyle.{action}`; replace `{action}` with the selected action.
Parameter descriptions supply exact `Batch args key` names, including manual
file actions: `open_workbook_id` becomes `args.workbookId`, not
`args.openWorkbookId`. A session-binding `workbook_session_id` becomes the
entry's `sessionId`, outside `args`. The optional `workbook_session_id` in
`powerquery_trace_read` is a trace filter instead: use `args.workbookSessionId`
for `powerquerytrace.list` and `powerquerytrace.summarize`. An entry's `sessionId`
does not filter those operations.
For example, with an existing session and a Sales sheet:

```json
{
  "action": "run",
  "workbook_session_id": "<session-id>",
  "stop_on_error": true,
  "commands": [
    {"command":"range.get-values","args":{"sheetName":"Sales","rangeAddress":"A1:B2"}},
    {"command":"sheet.list"}
  ]
}
```

An entry's `sessionId` overrides the default. Without a default, a successful
`session.open`, `session.create`, or `session.attach` supplies it for later
commands. Closing the default session clears it. Other returned values are
not substituted into later inputs.

The reply contains `results`, `totalCount`, `executedCount`, and `stoppedEarly`.
Each result retains the normal MCP JSON fields plus `index` (zero-based) and
`command`. File/session results use `workbook_session_id`, including successful
open/create/attach/save results; session capture happens before that conversion.
Any failed entry sets the overall `success:false` and MCP error
flag, even if later commands succeed. Check individual results and the number
processed. Cancellation stops further commands; inspect session state before
continuing. A batch never automatically undoes, saves, closes, or changes
calculation mode. Excel AutoSave can still persist edits.
Batch screenshots return JSON data, not native image content; use
`screenshot` separately when an image is needed.

### CLI batch

The executable provides the discovery path without a skill or external guide:

```cli
excelcli.exe --help
excelcli.exe list-actions range
excelcli.exe batch --help
excelcli.exe range set-values --help
```

`list-actions <command>` returns only the exact action names as compact JSON,
without starting the service or connecting to Excel. Omit `<command>` to list
the workbook command categories and their actions. Use action-specific help for
inputs and defaults; category-only help includes options for every action.
Reuse help already read for the same CLI version unless a detail is unresolved.

Batch help includes runnable PowerShell examples, input fields, session rules,
and result checks. Action-specific help maps its CLI flags to the exact
batch argument names. For example, `--sheet-name` maps to `sheetName`, and
`--range-address` maps to `rangeAddress`.
The entry's `sessionId` stays outside `args`. Arrays and objects are supplied
directly as JSON values, not strings containing JSON.

Both `--input <file>` and stdin accept a JSON array or one command per line.
Omitting `--input` or passing `--input -` reads stdin. For example, this
PowerShell check needs no workbook:

```cli
@'
[
  {"command":"diag.ping"},
  {"command":"diag.echo","args":{"message":"hello"}}
]
'@ | excelcli.exe batch --stop-on-error
```

An unrecognized space-separated command such as `diag ping` is rejected, with
the verified dotted spelling suggested when available. It is not automatically
corrected or executed. Invalid argument errors retain the accepted names and
point to action help; malformed input errors point to batch help.

Commands still run one at a time through the same execution path as individual
CLI calls. Standard output contains only the JSON result lines and is flushed
after each command. Standard error shows when each command starts, completes,
or fails, including in quiet mode. A started line is not proof of completion.
If a wait expires, inspect the session's eventual state rather than
automatically repeating writes or assuming earlier changes were undone.

Batch commands use the same group and action names as the CLI
(`group.action`, for example `worksheetstyle.set-tab-color`). Arguments use
camel-case names, not CLI flags; for example, `--timeout-seconds` becomes
`timeoutSeconds`. Check every NDJSON success
flag, the exit status, and expected command count. Use `--stop-on-error`;
otherwise errors do not stop later commands. Keep save/close outside the batch.

### Reading results

Individual CLI operations and batch items use the same JSON object:

```json
{"command":"range.get-values","success":true,"durationMs":12,"data":{"sheetName":"Sales","rangeAddress":"$A$1:$B$1","rowCount":1,"columnCount":2,"values":[[false,0]],"cellErrors":[]}}
```

Batch items add a zero-based `index` that matches the original input. There is
no `commandSummary` or nested `result` wrapper. Business fields are under
`data`; an operation without returned data can omit it. Read `success` and the
process exit code: delivery alone does not establish that the operation worked.
Failures exit nonzero and put the explanation under `error.message`, with
`error.category`, the original cause and session details when available.
Warnings and `partialState` are outside `data` and cannot be hidden by choosing
fields. Cancellation does not undo earlier changes.

`durationMs` measures the operation through its returned outcome, including
validation and, for individual commands, connection/startup. It excludes writing
the output. Batch timing excludes shared startup and earlier items. A feature's
own `data.durationMs` remains separate because it can measure different work.

MCP keeps its existing business-object result rather than the CLI outer object;
its actual tool error flag reports failures, and text and structured results
agree.

Results keep every array position in its original order, including empty arrays. Warnings,
cell errors, skipped reasons, partial results, inspection limits, dimensions,
and continuation details remain visible. Exact cell reads never shorten a
requested grid. General result-field selection is not supported.

For a scalar read, such as a chart axis number-format string, the complete
value is under CLI `data` or MCP `result`.

MCP screenshots return the native
image with its actual format and captured bounds; CLI `--output` still writes
the complete image. Capture limits and warnings remain visible.

Reads return full business data, except `powerquery.list` omits formula previews.
Use `powerquery view` (MCP: `powerquery_read` action `view`) for full M code. Use existing
bounded reads such as `workbook.inspect` and existing paging options when less
data is needed.

Operation output is JSON even without `--quiet` or redirection. Diagnostics go
to standard error; help and version output remain human-readable. Scripts using
the previous output must change root business-field lookups to `data`, batch
`result` lookups to `data`, and root error-text lookups to `error.message`.

### Running a batch job

This example assumes authorized edits and save/close of a workbook opened
exclusively for the job. `$path` is the supplied path, `Sales` already exists,
and target cells have been inspected. `commands.json` is a job-owned file.
For a reused session, report partial work without discarding earlier edits.

```cli
$path = [IO.Path]::GetFullPath($path)
$listed = excelcli -q session list | ConvertFrom-Json
if ($LASTEXITCODE -ne 0) { throw "Cannot inspect existing sessions." }
if ($listed.data.sessions | Where-Object { $_.filePath -eq $path }) {
    throw "Reuse the existing session; this job must not discard its unsaved work."
}

@'
[
  {"command":"range.set-values","args":{"sheetName":"Sales","rangeAddress":"A1:B2","values":[["Product","Amount"],["Widget",1250]]}},
  {"command":"range.set-number-format","args":{"sheetName":"Sales","rangeAddress":"B2","formatCode":"$#,##0.00"}}
]
'@ | Set-Content commands.json -Encoding utf8

$opened = excelcli -q session open $path | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or -not $opened.data.sessionId) { throw "Open failed; inspect session state." }
$sessionId = $opened.data.sessionId
$save = $false
$jobError = $null
try {
    $output = @(excelcli -q batch --session $sessionId --input commands.json --stop-on-error)
    $exit = $LASTEXITCODE
    $results = @($output | ConvertFrom-Json)
    if ($exit -ne 0 -or $results.Count -ne 2 -or ($results | Where-Object { -not $_.success })) {
        throw "Batch failed; this job will close without saving. Results: $($output -join ' ')"
    }
    $save = $true
}
catch {
    $jobError = $_
    throw
}
finally {
    try {
        $listed = excelcli -q session list | ConvertFrom-Json
        if ($LASTEXITCODE -ne 0) { throw "Cannot inspect cleanup state." }
        $owned = $listed.data.sessions | Where-Object { $_.sessionId -eq $sessionId }
        if (-not $owned -or -not $owned.canClose) { throw "Session missing or busy; inspect before shutdown." }
        $close = @('-q', 'session', 'close', '--session', $sessionId)
        if ($save) { $close += '--save' }
        excelcli @close
        if ($LASTEXITCODE -ne 0) { throw "Close failed; inspect the surviving session." }
    }
    catch {
        if ($jobError) {
            Write-Error "Cleanup also failed after $($jobError.Exception.Message): $_" -ErrorAction Continue
        }
        else { throw }
    }
}
```

Normal daemon shutdown leaves unsaved workbooks open and visible without saving
or discarding; it is not failure cleanup.
Report cleanup failures rather than killing Excel or claiming rollback.
See [recovery](behavioral-rules.md#sessions-and-failures).
