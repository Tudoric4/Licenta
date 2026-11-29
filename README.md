# Licenta — Industrial Visual Inspection

Bachelor-thesis project: a general-purpose desktop application for visual quality inspection.
Users build their own dataset from photos or a live camera on the inspection line, train an
ensemble of models on it, and inspect products with automatic retraining from operator
feedback. It is not tied to a specific product, line or factory.

## How it works

1. **Login** with two roles, Admin and Operator, stored in SQL Server.
2. **Dataset** — the Admin loads images of good products and marks defects with a brush tool
   (pixel mask + defect type).
3. **Dataset check** — the application verifies that there are enough images and that they
   are usable before training is allowed.
4. **Training** — PatchCore, SegFormer and U-Net++ are trained and combined by a logistic
   regression meta-model into the active model (the Champion).
5. **Inspection** — images from a folder or a live camera get a verdict (OK / DEFECT), the
   defect type and an overlay; results are saved to the database.
6. **Feedback and retraining** — operator feedback is collected; once enough new images are
   gathered a Challenger model is trained and replaces the Champion only if it scores better
   on a fixed test set.

The full flow is in [docs/flux-aplicatie.md](docs/flux-aplicatie.md).

## Technology

| Part | Technology |
|---|---|
| User interface | .NET 10, WPF, WPF-UI, MVVM |
| Database | SQL Server Express |
| Machine learning | Python server on localhost, PyTorch |
| Camera | OpenCvSharp4 |

## Repository layout

| Path | Contents |
|---|---|
| `Licenta/` | WPF application (windows, pages, resources, start-up) |
| `Licenta.Core/` | Services, view-models and data access, no WPF dependency |
| `Licenta.Tests/` | Unit and integration tests |
| `db/` | SQL Server migrations and the setup script |
| `ml/` | Python machine-learning server (not started yet) |
| `docs/` | Plan, diagrams and design documents |

## Status

Work in progress. Steps 1 and 2 of 9 are done: database setup, authentication, sessions and
the Admin / Operator roles (design in [docs/auth.md](docs/auth.md)); the application shell
with role-based navigation, user administration, English and Romanian, light and dark theme,
and locking after inactivity. The pages for projects, dataset, training, inspection and
history are still empty. The current step and what remains are in [memory.md](memory.md) and
[docs/plan.md](docs/plan.md) (in Romanian).

## Build

Requires Windows, the .NET 10 SDK and SQL Server Express.

```powershell
.\db\setup.ps1
```

```bash
dotnet build Licenta.slnx
```

```bash
dotnet run --project Licenta
```

On an empty database the application first asks you to create the administrator account.
