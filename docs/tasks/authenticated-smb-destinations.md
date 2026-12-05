# NAS credentials for existing backup jobs

Status: implementation ready for review. Live acceptance is pending. Tracks GitHub issue #31. The [decision log](../decisions.md#nas-backup-credentials) records Kelly's scope decisions. Where the original issue proposes new local caller or registration ownership checks, the decision log supersedes that part of the proposal.

## Goal

Let someone configure an existing or new MaxBackup job to write to a password-protected NAS share, including on Chonk, from the existing Windows service after a reboot and before anyone signs in. Existing jobs and registrations must continue to work on the same installation. Keep LocalSystem as the service account. NAS permissions decide whether the supplied NAS account can write; neither the Windows user's drive mapping nor their saved desktop credentials is part of the workflow.

## User workflow and why

| Action | CLI or config | Why |
| --- | --- | --- |
| Register | `max smb add '<UNC share>' '<NAS account>' [--id <id>]`; prompt for the password without displaying it. | Accept credentials without putting passwords in shell history or process arguments. A name such as `chonk-backup` is easy to recognize; a generated 12-character random ID is the default. Report the resulting ID. Reject a duplicate explicit ID and retry a generated collision without overwriting the existing entry. |
| Link a new job | `max jobs create '<name>' '<source>' '<UNC destination>' --smb-credential-id <id>` | Use the existing creation workflow; a new job must not need a follow-up JSON edit. |
| Link or change an existing job | `max jobs modify '<name>' --destination '<UNC destination>' --smb-credential-id <id>` | Store only `SmbCredentialId` beside the destination in job JSON. The credential is saved for the indicated server and share; a job can target a directory beneath it. Unrelated edits must preserve the link. |
| See the link | `max jobs list` shows the credential ID, or no ID when unlinked. | Let users inspect the job without exposing passwords. |
| Unlink | `max jobs modify '<name>' --clear-smb-credential` removes the field. | Clearing a link is a job edit, not a secret deletion. Other jobs can still use the saved credential. Reject supplying both link and clear in one command rather than guessing. |
| Test | `max smb test <id> '<UNC destination>'` asks the service to create, read, and delete a uniquely named probe file in the destination. | A desktop connection or successful registration is not proof that the service can write. |
| Maintain | `max smb rotate <id> '<NAS account>'` prompts for the new password and preserves the ID and share. `max smb remove <id>` explicitly deletes the saved credential, not job files or backup data. | Shared references remain stable during rotation. Missing credentials must be reported clearly by affected jobs. |

CLI changes and hand edits to `SmbCredentialId` use the same job format and execution rules. A UNC path is a full network path such as `\\backup.elto.red\kellye-desktop`, not a desktop drive letter. For example:

```powershell
max smb add '\\backup.elto.red\kellye-desktop' 'CHONK\your-smb-user' --id chonk-backup
max jobs modify 'Nightly backup' --destination '\\backup.elto.red\kellye-desktop' --smb-credential-id chonk-backup
max smb test chonk-backup '\\backup.elto.red\kellye-desktop'
```

## Implementation guardrails and why

- The service stores passwords separately using Windows-protected storage it can read as LocalSystem before sign-in. Persist only the ID in the job file. Never expose passwords in flags, outputs, errors, logs, or portable job exports. This protects the secret without changing who can use MaxBackup.
- Apply the registered credentials only to the intended SMB server and share, not to source reads or unrelated destinations. Do not let a changed destination silently reuse the secret against a different share. Keep connections isolated enough that jobs using different accounts on the same server do not borrow or disconnect one another's session. Validate Windows networking behavior with a real share rather than inferring it from a mock. If a platform limitation threatens this contract, document the evidence and options before expanding scope.
- Do not reject an SMB source merely because it is on the same server as an authenticated destination. Keep source reads on the existing authentication path, and use the saved credential only for destination operations. A conflict between those connections is an implementation issue to investigate, not a reason to add a server-name restriction.
- Reuse normal job scheduling, source scanning, includes and excludes, `.maxbackupignore`, incremental copy, and progress reporting. A bad credential or unreachable destination is a job failure, not a reason to fall back to guest, desktop credentials, or implicit service authentication. Only a job with no credential reference uses its existing authentication path.

## Do not include

- A special administrator-only mode, dedicated host, separate set of registrations, or a rule that stops normal registrations when NAS jobs are enabled. Those change the product instead of adding a destination to it.
- A new caller/registration ownership check, user-to-job permission system, admin-only MaxBackup commands, source ownership or ACL requirements, or broader hardening of the LocalSystem backup service. Keep existing access behavior; raise any separate security concern on its own rather than making a scope change here.
- A requirement to disable Windows DFS, change machine-wide SMB or registry policy, change the service account, add a scheduled task, or rely on a desktop or global drive mapping. Do not silently substitute one of these for authenticated SMB in the existing service. Support for DFS namespaces is not a completion requirement; do not advertise what has not been verified.
- A new copy engine, unrelated provider or installer changes, or deploying to the current PC as part of the code change. Use disposable fixtures for live verification; do not touch production backups or use production secrets by default.

## Completion checklist

- [ ] From the normal CLI, register a named ID and a default 12-character ID. Confirm the ID is shown, duplicate add cannot replace an existing record, and no password appears in arguments, job JSON, console output, errors, or logs. Verify the service can read the protected secret after restart without an interactive user session.
- [ ] Exercise create, modify, list, and clear end to end. Confirm CLI and equivalent JSON produce the same result. Confirm unrelated edits keep the link, clearing does not delete the credential, and another linked job still works. Validate bad references and unsupported destination combinations without an implicit-auth fallback.
- [ ] On an installed test Windows service running as LocalSystem, reboot and verify that a backup arrives before sign-in. Run against disposable writable shares on standalone Samba (representative of Chonk) and Windows SMB. Record how service identity and receipt of the resulting files were verified. A test of the desktop session or a local fake is not enough.
- [ ] In the same installation, run a normal job alongside a NAS job without re-registering existing jobs. Regression-test local, Azure, and implicit SMB jobs, and preserve file selection, `.maxbackupignore`, incremental behavior, and progress. Confirm separate accounts on the same SMB server stay separate.
- [ ] Run a job with a source share and an authenticated destination share on the same SMB server. Verify that the source uses its existing authentication and the destination uses the saved credential. Use fixtures that require different identities for source reads and destination writes so the test catches accidental credential reuse.
- [ ] Exercise the service-side write/read/delete probe and redacted errors for a missing credential, wrong password, unreachable share, wrong server/share binding, and write denial. Verify that failure in one job does not stop unrelated jobs. Confirm rotation preserves the ID and deletion causes a clear missing-credential error without deleting any backup files.
- [ ] Document the CLI help, setup, verification, and rollback. Run the full Windows test suite, record actual results, and open a reviewable PR targeting `master` with the checklist and live-test evidence or remaining gaps. A draft PR can expose gaps for review; do not mark the implementation complete until the acceptance checks pass. Do not merge as part of this task.

## Execution order

Start from a synced `master` in a clean worktree. Preserve the earlier admin-only prototype separately; do not merge or copy it wholesale. Build and verify the smallest compatible solution in stages: CLI and configuration round-trip, service credential storage and SMB connection, then a real before-sign-in backup. Tests that establish the agreed behavior come before implementation changes. Reuse only pieces that match this plan. If a test exposes a design constraint, show what failed and the compatible options before revising an agreed decision.

### Implementation stages

1. Exercise the normal CLI command actions with a disposable config and a service request double. Cover masked prompting, the SMB commands, and writing, preserving, displaying and clearing job references. Ask the service to validate the effective destination when linking or when changing the destination of a linked job. Match the UNC host and share as separate case-insensitive components, including when executing hand-edited jobs.
2. Persist SMB records from the service with CurrentUser DPAPI under its own Windows profile. Keep the registered share and ID stable on rotation. Validate again in the service on each run before accessing the destination. Fail the affected job and continue the scheduler loop when a record is unavailable or invalid.
3. Test a distinct Windows network logon session per authenticated job or probe. Connect without a drive letter or persistent mapping. Use synchronous impersonation scopes for destination operations only and open/read source files under the original service identity. Cover separate Windows logon sessions, including a source and destination on the same server that require different credentials. Use disposable fixtures to verify the redirector behavior and keep OS-level acceptance evidence separate from automated tests.

### Windows test evidence

Ran from the issue worktree using the installed Windows targeting SDK and restored NuGet assets. The baseline passed 146 tests across the shared and integration projects. The focused regression run passed 92 tests. The final solution run passed 177 tests, with no failures or skips. The SDK preview notice and the existing provider platform-analyzer warnings also appeared at baseline.

```powershell
$sdk = '-p:TargetPlatformSdkRootOverride=C:/Program Files (x86)/Windows Kits/10'
$platform = '-p:TargetPlatformDisplayName=Windows'
dotnet test MaxBackup.sln $sdk $platform -p:NuGetAudit=false
dotnet test Max.IntegrationTests/Max.IntegrationTests.csproj --no-restore --filter 'FullyQualifiedName~Smb|FullyQualifiedName~BackupExecutor|FullyQualifiedName~BackupIgnoreExecutor|FullyQualifiedName~JobsCommand|FullyQualifiedName~ServiceRootConfig' $sdk $platform
dotnet test MaxBackup.sln --no-restore $sdk $platform
```

The automated tests exercised parsed CLI commands, masked key handling, case-insensitive config edits, credential persistence across a fresh store instance, duplicate rejection, rotation and removal, exact share binding, job-scoped failure, probe cleanup, and file copy cancellation. The Windows token test verified that two disposable network logons had distinct authentication IDs and that synchronous impersonation restored the original identity. The scoped Windows connection uses `LogonUserW` with `LOGON32_LOGON_NEW_CREDENTIALS` and a temporary `WNetAddConnection2W` connection with no drive letter. [Windows logon API](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-logonuserw) · [Windows network connection API](https://learn.microsoft.com/en-us/windows/win32/api/winnetwk/nf-winnetwk-wnetaddconnection2w)

### Live acceptance pending

No disposable Samba or Windows SMB fixture was available. The automated tests ran as the desktop test identity and did not authenticate to an SMB server. Use the existing acceptance checklist on a disposable installation to verify the LocalSystem service can decrypt and write after a reboot before sign-in. On each SMB server, use an implicit source share and a credentialed destination share on the same hostname, with different permissions so the wrong identity cannot succeed. Verify the accounts from the server and confirm both jobs using different destination accounts work without disrupting each other. Repeat the test with wrong credentials, a read-only share, and an unavailable share, and watch a neighboring job complete. A live Azure backup and an implicit SMB backup alongside the NAS job also remain to be exercised.

The authenticated copy uses separate source and destination file handles, preserves the primary file data and basic timestamps and attributes, and publishes the completed file by rename. NTFS alternate data streams are outside this authenticated copy path. Use direct SMB shares for acceptance. DFS referrals have not been verified.
