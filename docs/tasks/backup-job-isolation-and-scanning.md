# Isolate backup job and scan failures

## Context

In MaxBackup 0.2.36 an unreadable Azure credential can abort a worker pass before later jobs run. A denied directory listing can also abort a whole-drive scan. [Issue #30](https://github.com/kellyelton/MaxBackup/issues/30)

## Acceptance criteria

- [x] The worker logs the failed job and provider with safe error details, attempts later jobs in the same pass, and stops on shutdown cancellation.
- [x] Local and cloud jobs log each unreadable nested subtree as incomplete coverage and back up accessible siblings. An unreadable source root or a failure reading ignore rules still aborts the affected job.
- [x] Job log scopes use the configured name and omit the conflicting literal `name=asdf` property.

## Verification

The worker test reproduced Azure initialization failure with synthetic encrypted data. With the fix, the worker reached a fixture UNC connector and copied a file in the next local job. Windows access-control fixtures reproduced the scan failure and verified the incomplete-scan warning, sibling transfers, and the unreadable-root error. The Serilog fixture reproduced the conflicting structured property. Both message templates rendered the configured name in the fixture even before the scope fix.

The focused suite passed 82 tests. The full solution passed 184 tests, with 176 integration tests and 8 shared tests. The owner separately confirmed an end-to-end authenticated Chonk copy on the installed version when that job ran before the Azure failure. Live service behavior with the worktree fixes remains unverified.
