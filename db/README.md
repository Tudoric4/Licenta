# db

SQL Server scripts for Licenta: schema, stored procedures and permissions. The design and the
exact contract (tables, procedures, result columns, status codes) are in `docs/auth.md`
(accounts and sessions), `docs/dataset.md` (projects and dataset), `docs/evaluare-dataset.md`
(dataset evaluation), `docs/antrenare.md` (training runs and models), `docs/inspectie.md`
(inspections and their history) and `docs/feedback.md` (feedback and re-training).

| Path | Purpose |
|---|---|
| `migrations/NNN_name.sql` | Schema migrations, applied in order. `001_auth.sql`: users, sessions, login throttling, audit. `002_users_admin.sql`: user administration (list, enable/disable, password reset, unlock) and per-user preferences. `003_projects_dataset.sql`: projects, defect types, images and annotations (contract in `docs/dataset.md`). `004_dataset_evaluation.sql`: per-project quality thresholds, the dataset stamp and the stored dataset evaluations (contract in `docs/evaluare-dataset.md`). `005_training.sql`: training runs and stored models, with the training gate enforced by the database (contract in `docs/antrenare.md`). `006_training_lease.sql`: the lease that allows one training per project at a time, renewed by a heartbeat without a session (`docs/antrenare.md`). `007_inspections.sql`: the results of the Champion, their history with a retention of 10 000 per project, and the procedures any active user may call (contract in `docs/inspectie.md`). `008_inspection_auto_record.sql`: the automatic recording interval of a camera inspection, kept on the project (`docs/inspectie.md`). `009_feedback_retraining.sql`: the operator's feedback on recorded inspections (the confirmed picture enters the training part of the dataset, never the test part) and the re-training from feedback, with the promotion rule applied by the database in one transaction (contract in `docs/feedback.md`). `010_threshold_rule_complete_repeat.sql`: a training run may have no miss rate (`TrainingRuns.MaxMissRatePermille` is nullable: the automatic threshold rule), and a completion sent again with the same result is answered with the model it already made (`docs/antrenare.md`). `011_feedback_undo.sql`: taking back a feedback given by mistake (`usp_Feedback_Undo`, which names the feedback by `FeedbackId` and `InspectionId`: the user who gave it or an Admin, only while the picture has not been used by a re-training or by a training run that succeeded and nothing is training; it removes exactly the picture that feedback added, never a test picture; a repeated undo is the same success and writes nothing) and the audit of it (`dbo.FeedbackUndos`, with the file keys of the removed picture); `usp_Feedback_Add` now names the existing feedback at status 3; `usp_Retraining_Queue_List` counts through one covering index (no deadlock with an undo); contract in `docs/feedback.md`. `012_remembered_login.sql`: staying signed in on a computer (`dbo.RememberedLogins`, only the SHA-256 of each token; `usp_Remember_Create` for the account of a valid session, at most 10 per account; `usp_Remember_Resume`, a new session without a password while the account is active, its password unchanged and the login used in the last 90 days; `usp_Remember_Forget`; the trigger `trg_Users_EndRememberedLogins` removes them on deactivation or password change; audit event `SessionResumed`; contract in `docs/auth.md`). |
| `setup.ps1` | Creates the database and applies pending migrations. |
| `tools/unlock-user.sql` | Manual script for a DBA: clears the login pause of one username. |

## Setup (Windows)

Run from the repository root, in Windows PowerShell 5.1 or PowerShell 7, as a Windows account
that is an administrator of the SQL Server instance. No `sqlcmd` is needed.

```powershell
.\db\setup.ps1                                  # localhost\SQLEXPRESS, database LicentaDb
.\db\setup.ps1 -Server 'PC\SQLEXPRESS' -Database LicentaDb
.\db\setup.ps1 -GrantTo 'LINE-PC\operator1'     # let a Windows account use the application
.\db\setup.ps1 -Reset                           # drop and recreate: ALL DATA IS DELETED
```

- Re-running is safe: only migrations newer than `dbo.SchemaVersion` are applied.
- Each migration runs in one transaction. If it fails, it is rolled back and the script exits
  with a non-zero code.
- `-Reset` asks you to type the database name; `-Force` skips that (for scripts only).
- A newly created database gets Query Store turned off (defence in depth: plans can hold
  parameter values; the procedures never pass secrets to queries anyway). Where the server
  does not support this, the script warns and continues.
- `-ConnectionString` replaces `-Server` and Windows authentication (automated tests with SQL
  authentication). It must point to `master`; it is never printed.
- The default connection is encrypted with `TrustServerCertificate=True`, because a local SQL
  Server Express uses a self-signed certificate.

After setup, start the application: on an empty database it asks you to create the first
administrator. Do this right after installing (see "What the design does not cover" in
`docs/auth.md`).

## Permissions

The application connects with the user's Windows account. That account must be a member of
the role `licenta_app` (`-GrantTo` does this), which has only `EXECUTE` on schema `app`. It
cannot read or change any table and cannot call schema `internal`; the procedures reach them
through ownership chaining (all schemas are owned by `dbo`).

Do not grant anything else to `licenta_app`, and do not make application users `db_owner`.

## Writing a migration

- File name `NNN_short_name.sql`, the next free number.
- No `USE`, no `sqlcmd` syntax (`:setvar`, `$(var)`), no `BEGIN TRAN` / `COMMIT`: the runner
  wraps the whole file in one transaction. Separate batches with `GO` alone on a line.
- Start with a guard that fails if the migration was already applied; end with
  `INSERT INTO dbo.SchemaVersion (Version, Description) VALUES (NNN, N'...')`. The runner
  refuses a migration that does not record its version.
- Stored procedures: `SET NOCOUNT ON; SET XACT_ABORT ON;`, parameterized only, no dynamic SQL.
- Every procedure in schema `app` then refuses to run inside a caller's transaction
  (`SET IMPLICIT_TRANSACTIONS OFF; IF @@TRANCOUNT > 0 THROW 50002, ...`): a caller could
  otherwise keep the procedure's locks and block every login. A test calls each procedure
  inside a transaction and expects that error; add new procedures to its list
  (`UserAdminHardeningIntegrationTests.AllProcedures`).
- A procedure that already exists is changed with `ALTER PROCEDURE` in a new migration, with
  its whole body. `002_users_admin.sql` re-creates the procedures of 001, so their current
  text is there.
- Copy every parameter into a local variable first (secrets only as `SHA2_256` hashes) and use
  only the locals in queries and calls: sniffed parameter values are stored in plans.

## Unlocking a username

Pauses after failed logins end on their own (at most 15 minutes). To end one early, open
`tools/unlock-user.sql` in SSMS, connected to the Licenta database as an administrator, set
`@Username` and execute it.
