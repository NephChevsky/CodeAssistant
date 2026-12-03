Write the post-implementation report for the plan "{{planTitle}}" in repository "{{repositoryName}}".

## Run summary
{{runSummary}}

## Changed files (BaseCommit..HEAD)
{{diffStat}}

## Available roots
{{roots}}

## Agent sessions
{{sessions}}

Session logs live in the `session:<id>` roots. `events.jsonl` is JSON Lines: one JSON event per line. Parse it with {{run_command}} (PowerShell 7 / pwsh, for example `Get-Content events.jsonl | ConvertFrom-Json | Where-Object type -eq 'tool.execution_complete'`) and search it with {{grep_search}} on the session roots. Agents marked "logs unavailable" cannot be inspected; mention that in the report.

Review the full branch with {{git_diff}} against the plan below, then follow the report structure from your instructions and finish with {{submit_report}}.

## Plan
{{planJson}}
