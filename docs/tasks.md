# MaxBackup Task Backlog

Ordered list of tasks to complete. Check off tasks as they're completed.

---

## Current Tasks

- [ ] [authenticated-smb-destinations](tasks/authenticated-smb-destinations.md) - Register NAS credentials and link them to existing jobs without changing normal backups
- [ ] [reorder-release-deploy-steps](tasks/reorder-release-deploy-steps.md) - Move Chocolatey deploy before WinGet in release workflow

### Future Enhancements

- [ ] [azure-blob-restore-capability](tasks/azure-blob-restore-capability.md) - Implement download/restore from Azure Blob Storage
- [ ] [aws-s3-provider](tasks/aws-s3-provider.md) - Implement AWS S3 storage provider

---

## Completed Tasks

- [x] [backup-job-isolation-and-scanning](tasks/backup-job-isolation-and-scanning.md) - Keep unrelated jobs and accessible source folders running after scoped failures *(completed 2026-12-09)*
- [x] [folder-backup-ignore](tasks/folder-backup-ignore.md) - Add repository-specific `.maxbackupignore` exclusions *(completed 2026-10-12; implementation validated, awaiting PR review)*
- [x] [backup-executor-provider-integration](tasks/backup-executor-provider-integration.md) - Integrate IStorageProvider into BackupExecutor *(completed 2026-01-12)*
- [x] [cloud-backup-progress-reporting](tasks/cloud-backup-progress-reporting.md) - Add upload progress logging *(completed 2026-01-12)*
- [x] [provider-credential-encryption](tasks/provider-credential-encryption.md) - Encrypt provider credentials using Windows DPAPI *(completed 2026-01-12)*
- [x] Azure Blob Storage Provider Phase 1 - Provider infrastructure, CLI commands, job integration *(completed 2026-01-12)*
