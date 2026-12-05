# ml

Local machine-learning server of the Licenta application (FastAPI + uvicorn). The desktop
application starts it on demand as a child process and stops it after a period of inactivity.
The HTTP contract is `docs/api.md`; this folder implements it.

- `licenta_ml/server/` - the server: settings, security gate (token, Host, body limit), `/health`,
  `/gpu` (NVML only, no PyTorch), `/shutdown`, the job system and the `environment_check` and
  `dataset_evaluation` jobs.
- `licenta_ml/dataset_quality/` - the `dataset_evaluation` job (`docs/evaluare-dataset.md`):
  `params.py` validates the request, `scan.py` reads every working copy and mask once (one at a
  time) into small statistics, `quantity.py` and `quality.py` are the pure checks, `scoring.py`
  builds the score, verdict and report, `evaluate.py` runs the phases. The checks that need
  PyTorch (diversity, estimate) are imported only when a job runs, never at server start-up.
- `licenta_ml/dataset_quality/` (continued) - `features.py`, `diversity.py`, `estimate.py` and
  `deep.py` are the checks that need the backbone; they are skipped, and the report says so,
  when PyTorch or the weights are missing.
- `licenta_ml/models/` - the network definitions, written in the project (no timm,
  torchvision or transformers): the pretrained WideResNet50-2 backbone (`backbone.py`,
  `wide_resnet.py`); the segmentation networks behind one entry point (`segmentation.py`):
  SegFormer-B0 (`mit.py`, `segformer.py`) and U-Net++ with a ResNet-34 encoder (`resnet.py`,
  `unetpp.py`); `pretrained.py` is the registry of the pretrained files (name, pinned address,
  size, SHA-256, licence).
- `licenta_ml/retraining/` - the `model_evaluation` job (`docs/feedback.md`): a kept model measured on the
  test images with the very code of the training job's `testing` stage (`params.py`, `evaluate.py`).
- `licenta_ml/tools/fetch_weights.py` - downloads every file of that registry into `weights/`
  (run by `setup.ps1`; the server itself never touches the network).
- `tests/` - pytest suite; runs on CPU on Windows and Linux. Tests that need PyTorch or the
  weights are skipped where those are not installed.
- `requirements-pip.lock` - pip itself, pinned with hashes; installed first.
- `requirements.lock` - server and test dependencies, pinned with hashes.
- `requirements-torch.lock` - PyTorch with CUDA for Windows, pinned with hashes.

## Setup (Windows)

```powershell
.\ml\setup.ps1              # creates ml\.venv, installs everything including PyTorch + CUDA, downloads the weights
.\ml\setup.ps1 -SkipTorch   # without PyTorch (fast; enough for the server and the tests)
.\ml\setup.ps1 -Recreate    # deletes ml\.venv first
```

Python 3.11-3.13 is required (the newest one found by the `py` launcher is used).

On Linux (tests only):

```bash
cd ml
python3 -m venv .venv
.venv/bin/python -m pip install --require-hashes -r requirements.lock
.venv/bin/python -m pip install --no-deps --no-build-isolation -e .
```

## Tests

From `ml/`:

```bash
.venv/Scripts/python -m pytest      # Windows
.venv/bin/python -m pytest          # Linux
```

## How the application starts the server

The application runs `ml/.venv/Scripts/python.exe -I -X utf8 -m licenta_ml.server` with
`LICENTA_ML_TOKEN` (64 hex characters, new for every process) and `LICENTA_ML_DATA_ROOT`
(absolute path) in the environment, and usually `LICENTA_ML_PARENT_WATCH=stdin`. The server
binds `127.0.0.1` on a free port and writes exactly one line to standard output,
`LICENTA_ML_READY port=<n>`; logs go to standard error. Every request needs
`Authorization: Bearer <token>`. `POST /shutdown` stops it (exit code 0); invalid settings exit
with code 2.
