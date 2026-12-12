# Serverul ML — contractul API

Document de referință de la Pasul 3. Serverul Python (`ml/licenta_ml/server`) și clientul C#
(`Licenta.Core/Ml`) se scriu după acest contract. Dacă una dintre părți trebuie să devieze, se
corectează întâi documentul, în același commit.

Versiunea contractului: **1** (`api_version` din `GET /health`). Clientul refuză un server cu
altă versiune.

## Cine cu cine vorbește

- Serverul este un proces copil al aplicației, pornit la cerere (vezi `docs/plan.md`, Pasul 3).
  Nu este un serviciu de rețea: ascultă doar pe `127.0.0.1` și acceptă doar aplicația care l-a
  pornit.
- Aplicația are încredere în server (este codul ei). Serverul nu are încredere în nimeni
  altcineva de pe calculator: orice cerere fără token valid este respinsă.
- Serverul nu se conectează la baza de date. Tot ce are nevoie primește în cereri; tot ce
  produce întoarce în răspunsuri sau scrie pe disc, sub rădăcina de date. Drepturile
  utilizatorului (Admin / Operator) se verifică în continuare în baza de date, de către
  aplicație, înainte ca ea să ceară ceva serverului.

## Pornirea procesului

Aplicația pornește `<ServerDirectory>/.venv/Scripts/python.exe` (pe Linux `.venv/bin/python`)
cu argumentele `-I -X utf8 -m licenta_ml.server`, fără fereastră, cu intrarea și ieșirile
redirectate. `-I` (mod izolat) face ca Python să ignore variabilele `PYTHON*` și folderul
curent; pachetul `licenta_ml` este instalat în mediul virtual de `ml/setup.ps1`.

### Variabile de mediu primite de server

| Variabilă | Obligatorie | Conținut |
|---|---|---|
| `LICENTA_ML_TOKEN` | da | Token-ul cererilor: 64 de cifre hexazecimale (256 de biți aleatorii), nou la fiecare pornire a procesului. Serverul îl citește și îl șterge imediat din mediul propriu, ca să nu fie moștenit de procesele pornite de el. Pe Windows, `python.exe` din mediul virtual este un lansator care pornește interpretorul real ca proces copil; lansatorul păstrează variabila în mediul lui cât trăiește. Mediul unui proces poate fi citit doar de același cont Windows |
| `LICENTA_ML_DATA_ROOT` | da | Calea absolută a rădăcinii de date. Orice cale primită în cereri este relativă la ea |
| `LICENTA_ML_PARENT_WATCH` | nu | `stdin`: serverul se oprește singur când intrarea standard se închide (adică atunci când aplicația dispare, oricum ar dispărea) |
| `LICENTA_ML_MAX_BODY_BYTES` | nu | Dimensiunea maximă a corpului unei cereri; implicit 33554432 (32 MiB) |

Token-ul nu apare în linia de comandă, în log, în răspunsuri sau în mesaje de eroare. Un
token lipsă sau cu alt format oprește pornirea (cod de ieșire 2).

### Portul

Serverul alege portul: leagă un socket pe `127.0.0.1`, portul 0, cu folosire exclusivă
(`SO_EXCLUSIVEADDRUSE` pe Windows), deci alt proces nu poate asculta pe același port. După ce
socketul ascultă, serverul scrie pe ieșirea standard **o singură linie**:

```
LICENTA_ML_READY port=<număr>
```

Nimic altceva nu se scrie pe ieșirea standard; logul merge pe ieșirea de eroare. Aplicația
citește portul de pe această linie — un canal pe care îl poate scrie doar procesul pornit de
ea — și abia apoi trimite prima cerere cu token. Astfel token-ul nu ajunge niciodată la un alt
proces care ar ocupa între timp un port ales dinainte.

### Oprirea

1. Normal: `POST /shutdown`. Serverul anulează jobul în curs, răspunde și iese cu codul 0.
2. Dacă procesul nu a ieșit în câteva secunde, aplicația oprește tot arborele de procese.
3. Dacă aplicația dispare fără să apuce să facă asta: intrarea standard a serverului se
   închide și el iese singur (`LICENTA_ML_PARENT_WATCH=stdin`); pe Windows procesul este în
   plus într-un Job Object care îl oprește odată cu aplicația.

## Reguli comune tuturor cererilor

- **Adresă:** `http://127.0.0.1:<port>`. Fără TLS: traficul nu părăsește calculatorul.
- **Autentificare:** antetul `Authorization: Bearer <token>`, la fiecare cerere, inclusiv
  `/health`. Comparația se face în timp constant. Fără token valid: `401`, cod `unauthorized`,
  fără alt detaliu.
- **Antetul `Host`** trebuie să fie exact `127.0.0.1:<port>`; altfel `400`, cod `bad_host`
  (apără de pagini web care ar trimite cereri către server prin browser).
- **Fără CORS**, fără pagini de documentație (`/docs`, `/openapi.json` nu există).
- **Corp:** JSON UTF-8 (`Content-Type: application/json`), dacă endpoint-ul nu spune altfel.
  Un corp mai mare decât limita: `413`, cod `payload_too_large`, fără a fi citit în întregime.
- **Nume de câmpuri:** `snake_case`. Câmpurile necunoscute dintr-o cerere sunt respinse (`422`).
- **Timp:** UTC, format ISO 8601 cu `Z` (`2026-11-30T10:15:00.123Z`).
- **Căi de fișiere:** mereu relative la rădăcina de date, cu `/` ca separator. Sunt respinse
  (cod `invalid_path`): căile absolute, literele de unitate, căile UNC, `..`, caracterele de
  control, `:` (fluxuri alternative NTFS), numele rezervate de Windows și orice cale care,
  după rezolvarea legăturilor simbolice, iese din rădăcină.

### Erori

Orice răspuns cu stare `4xx` sau `5xx` are corpul:

```json
{ "error": { "code": "job_not_found", "message": "The job does not exist." } }
```

`code` este stabil și este singurul lucru pe care clientul se bazează. `message` este un text
generic în engleză, pentru log; nu conține căi, valori primite sau urme de execuție. Detaliile
unei erori interne ajung doar în logul serverului.

Două răspunsuri nu au acest corp, pentru că sunt date de uvicorn înainte ca cererea să ajungă
la codul serverului; au corp text simplu, fără nimic din cerere:

- `400` pentru o cerere HTTP malformată (două antete `Host`, `Content-Length` invalid, antete
  de peste 16 KB);
- `503` când toate cele 64 de conexiuni permise sunt ocupate.

Clientul le tratează după starea HTTP: `400` ca cerere respinsă, orice `503` ca server
indisponibil.

Un răspuns `401` sau `400 bad_host` închide și conexiunea (`Connection: close`). O conexiune
care nu trimite un antet de cerere complet în 5 secunde este închisă de server.

| Stare | `code` | Când |
|---|---|---|
| 400 | `bad_host` | Antet `Host` neașteptat |
| 401 | `unauthorized` | Token lipsă sau greșit |
| 404 | `not_found` | Rută inexistentă |
| 404 | `job_not_found` | Job necunoscut sau deja uitat |
| 405 | `method_not_allowed` | Metodă neacceptată pe rută |
| 409 | `gpu_busy` | Există deja un job activ (sau, de la Pasul 7, o sesiune de inspecție) |
| 413 | `payload_too_large` | Corp peste limită |
| 422 | `invalid_request` | Corp sau parametri invalizi (fără a repeta valorile primite) |
| 422 | `invalid_path` | Cale respinsă de regulile de mai sus |
| 422 | `unknown_job_kind` | Tip de job necunoscut |
| 500 | `internal_error` | Eroare neașteptată |
| 503 | `shutting_down` | Serverul se oprește și nu mai primește joburi |

## Endpoint-uri de la Pasul 3

### `GET /health`

Răspuns rapid, fără GPU și fără PyTorch.

```json
{
  "status": "ok",
  "api_version": 1,
  "server_version": "0.10.0",
  "uptime_seconds": 12.4,
  "torch_loaded": false,
  "active_job_id": null
}
```

`torch_loaded` spune dacă PyTorch a fost deja importat în proces (adică dacă procesul este
încă „ușor”). `active_job_id` este jobul în așteptare sau în lucru, dacă există.

### `GET /gpu`

Informații despre placa video, citite prin NVML. Nu importă PyTorch și nu creează un context
CUDA. NVML este inițializat și închis la fiecare apel, ca procesul să nu țină placa trează.

```json
{
  "available": true,
  "reason": null,
  "name": "NVIDIA GeForce RTX 4060 Laptop GPU",
  "vram_total_mb": 8188,
  "vram_free_mb": 7116,
  "vram_used_mb": 841,
  "driver_version": "617.42",
  "cuda_driver_version": "13.4",
  "temperature_c": 47,
  "utilization_percent": 3
}
```

Fără placă NVIDIA sau fără NVML răspunsul este tot `200`, cu `available: false`, `reason`
egal cu `nvml_unavailable` sau `no_device`, iar restul câmpurilor `null`. Se raportează prima
placă (indexul 0). `cuda_driver_version` este versiunea CUDA maximă suportată de driver;
`temperature_c` și `utilization_percent` pot fi `null` dacă placa nu le oferă.

### `POST /shutdown`

Fără corp. Răspuns `202`: `{ "status": "shutting_down" }`. Jobul în curs este anulat. După
acest răspuns serverul nu mai acceptă joburi (`503`) și procesul iese în cel mult câteva
secunde.

### Joburi

Un job este o operație de durată care rulează în server, pe un fir separat. **Cel mult un job
este activ** (în așteptare sau în lucru) la un moment dat: GPU-ul are 8 GB.

Obiectul `Job`:

```json
{
  "id": "5f0c0c7e7a7b4f0c9a1d2e3f4a5b6c7d",
  "kind": "environment_check",
  "state": "running",
  "progress": 0.5,
  "stage": "loading_torch",
  "created_at": "2026-11-30T10:15:00.123Z",
  "started_at": "2026-11-30T10:15:00.130Z",
  "finished_at": null,
  "result": null,
  "error": null
}
```

| Câmp | Conținut |
|---|---|
| `id` | 32 de cifre hexazecimale, generate aleatoriu de server |
| `kind` | Tipul jobului |
| `state` | `queued`, `running`, `succeeded`, `failed`, `cancelled` |
| `progress` | Număr între 0 și 1, care nu scade |
| `stage` | Cod scurt al etapei curente (definit de fiecare tip de job) sau `null` |
| `result` | Obiect definit de tipul jobului; prezent doar în starea `succeeded` |
| `error` | `{ "code", "message" }`, doar în starea `failed`; aceleași reguli ca la erorile HTTP. `code` este `internal_error` sau un cod definit de tipul jobului |

Stările `succeeded`, `failed` și `cancelled` sunt finale. Serverul ține minte ultimele 20 de
joburi terminate; cele mai vechi răspund `404 job_not_found`. Joburile nu supraviețuiesc
opririi procesului: ce trebuie păstrat este scris de aplicație în baza de date.

| Cerere | Răspuns |
|---|---|
| `POST /jobs` cu `{ "kind": "...", "params": { ... } }` | `202` și obiectul `Job`. `409 gpu_busy` dacă există un job activ; `422 unknown_job_kind`; `422 invalid_request` dacă `params` nu se potrivește tipului |
| `GET /jobs/{id}` | `200` și obiectul `Job`; `404 job_not_found` |
| `GET /jobs` | `200` și `{ "jobs": [ ... ] }`, cele mai noi întâi |
| `DELETE /jobs/{id}` | Cere anularea. `202` și obiectul `Job` dacă jobul era activ (starea devine `cancelled` când firul se oprește efectiv); `200` și obiectul `Job` neschimbat dacă era deja terminat; `404 job_not_found` |

Tipurile de joburi: `environment_check`, `dataset_evaluation`, `training` și `model_evaluation`,
definite mai jos.

`params` poate lipsi; atunci este `{}`. Anularea este cooperativă: jobul verifică cererea de
anulare între etape (la antrenare, între loturi), deci poate dura puțin.

#### Tipul `environment_check` (Pasul 3)

Verifică instalarea PyTorch: îl importă, vede dacă poate folosi placa video și face un calcul
mic pe ea. Este primul moment în care procesul încarcă PyTorch și creează un context CUDA.
Fără parametri.

Etape (`stage`): `loading_torch`, `checking_cuda`, `testing_gpu`.

Rezultat:

```json
{
  "torch_installed": true,
  "torch_version": "2.15.0+cu132",
  "cuda_available": true,
  "cuda_version": "13.2",
  "device_name": "NVIDIA GeForce RTX 4060 Laptop GPU",
  "gpu_test_passed": true
}
```

Lipsa PyTorch nu este o eroare a jobului: starea este `succeeded`, cu `torch_installed: false`
și restul câmpurilor `null` (`gpu_test_passed: false`). La fel, PyTorch fără CUDA dă
`cuda_available: false`, iar un calcul de probă care eșuează dă `gpu_test_passed: false`.
`cuda_version` este versiunea CUDA cu care a fost compilat PyTorch (`null` la o variantă doar
pentru procesor). Jobul ajunge `failed` doar la o eroare neașteptată, de exemplu un PyTorch
instalat care nu se poate încărca.

Precizări despre joburi, valabile pentru orice tip:

- Ordinea verificărilor la `POST /jobs`: `shutting_down`, `unknown_job_kind`,
  `invalid_request`, `gpu_busy`.
- O cerere de anulare sosită chiar când jobul se termină câștigă: starea finală este
  `cancelled`, iar rezultatul se pierde.
- Clientul C# anulează jobul și atunci când nu îl mai poate urmări (o interogare a expirat
  sau a fost refuzată), ca jobul să nu rămână activ fără ca cineva să îl aștepte.

#### Tipul `dataset_evaluation` (Pasul 5)

Evaluează datasetul unui proiect. Ce verifică și cum se calculează scorul este în
`docs/evaluare-dataset.md`; aici este doar forma cererii și a răspunsului.

Parametri:

```json
{
  "thresholds": { "min_ok_images": 100, "min_images_per_defect_type": 30, "min_test_images": 300, "target_permille": 990 },
  "defect_types": [ { "class_index": 1, "active": true } ],
  "images": [
    {
      "id": 1024,
      "path": "projects/0f8fad5bd9cb469fa16570867728950e/work/7c9e6679742540de944be07fc1f90ae7.png",
      "label": "defect",
      "split": "train",
      "mask_path": "projects/0f8fad5bd9cb469fa16570867728950e/masks/3f2504e04f8911d39a0c0305e82c3301.png",
      "source_width": 1600,
      "source_height": 1200,
      "content": [0, 64, 512, 384],
      "group": 17
    }
  ]
}
```

| Câmp | Reguli |
|---|---|
| `thresholds.min_ok_images`, `.min_images_per_defect_type` | 1–100000 |
| `thresholds.min_test_images` | 1–100000 |
| `thresholds.target_permille` | 900–999 |
| `defect_types` | 0–32 intrări; `class_index` 1–255, fără repetări |
| `images` | 0–20000 intrări; `id` întreg 1–2^63−1, fără repetări |
| `images[].path` | Exact forma `projects/<32 hex>/work/<32 hex>.png`, cu litere mici; aceeași cheie de proiect la toate imaginile și măștile |
| `images[].label` | `ok` sau `defect` |
| `images[].split` | `train` sau `test` |
| `images[].mask_path` | `null` sau exact forma `projects/<32 hex>/masks/<32 hex>.png`; permis doar la `defect` |
| `images[].source_width`, `.source_height` | 1–12000: mărimea, în pixeli ai originalului, a zonei din care s-a făcut copia de lucru (toată poza sau zona de interes) |
| `images[].content` | `[x, y, lățime, înălțime]`: dreptunghiul din copia de lucru de 512×512 care conține poza (restul este completare cu negru); `x, y ≥ 0`, `lățime, înălțime ≥ 1`, `x + lățime ≤ 512`, `y + înălțime ≤ 512` |
| `images[].group` | Întreg 1–2^63−1: numărul grupului de aproape-duplicate al imaginii (același număr pentru imaginile cu același `GroupKey` în bază; cheia însăși nu părăsește aplicația). Estimarea ține un grup întreg în aceeași parte a validării încrucișate |

Orice abatere este `422 invalid_request` la `POST /jobs`, înainte ca jobul să existe. Căile
trec în plus prin regulile comune (`invalid_path` nu apare aici: forma fixă le exclude deja pe
toate cele respinse de acele reguli; verificarea „rămâne în rădăcină după rezolvarea
legăturilor” se face la deschiderea fiecărui fișier, iar un fișier care nu o trece este
raportat ca imagine sau mască necitibilă).

Un fișier se deschide doar dacă are cel mult 8 MiB și este decodat doar ca PNG; trebuie să
aibă exact 512×512 (masca: un canal de 8 biți). Un fișier care lipsește sau nu respectă asta
nu oprește jobul: devine constatarea `unreadable_image` / `unreadable_mask`.

Etape (`stage`): `reading_images`, `checking`, `loading_model`, `extracting_features`,
`checking_diversity`, `estimating`. Anularea este verificată la fiecare imagine citită și la
fiecare lot de trăsături.

Rezultat:

```json
{
  "engine_version": "0.5.0",
  "score": 40,
  "verdict": "red",
  "duration_seconds": 12.3,
  "device": "cuda",
  "summary": {
    "images": 380, "ok": 300, "defect": 80, "train": 304, "test": 76, "annotated": 78,
    "defect_types": [ { "class_index": 1, "images": 50, "train": 40, "test": 10 } ]
  },
  "groups": [
    { "name": "quantity", "status": "done", "reason": null, "score": 80 },
    { "name": "quality", "status": "done", "reason": null, "score": 90 },
    { "name": "diversity", "status": "skipped", "reason": "backbone_unavailable", "score": null },
    { "name": "estimate", "status": "done", "reason": null, "score": 60 }
  ],
  "findings": [
    {
      "code": "too_few_defect_images",
      "group": "quantity",
      "severity": "error",
      "class_index": 1,
      "values": { "have": 15, "need": 30, "missing": 15 },
      "image_ids": [],
      "image_count": 0
    }
  ],
  "estimate": {
    "metric": "auroc",
    "target": 0.99,
    "points": [ { "ok_train_images": 20, "value": 0.91, "spread": 0.02 } ],
    "trend": "improving",
    "ok_train_needed": 140
  }
}
```

| Câmp | Conținut |
|---|---|
| `score` | Întreg 0–100 |
| `verdict` | `red`, `yellow`, `green` |
| `device` | `cuda`, `cpu` sau `null` (nicio grupă nu a avut nevoie de PyTorch) |
| `summary.defect_types` | Câte o intrare pentru fiecare tip primit, în ordinea `class_index`; numără pozele a căror mască îl conține |
| `groups` | Exact cele patru grupe, în această ordine. `status`: `done` sau `skipped`; `reason`: `null` la `done`, altfel `torch_unavailable`, `backbone_unavailable`, `not_enough_data`; `score`: 0–100 la `done`, `null` la `skipped` |
| `findings[].group` | `quantity`, `quality`, `diversity`, `estimate`, `environment` |
| `findings[].severity` | `error`, `warning`, `info` |
| `findings[].class_index` | Tipul de defect la care se referă constatarea sau `null` |
| `findings[].values` | Nume → număr întreg (fără text, fără valori cu virgulă) |
| `findings[].image_ids` | Cel mult 200 de id-uri, în ordine crescătoare; `image_count` este numărul total |
| `estimate` | `null` dacă grupa nu a rulat. `points`: 4 puncte, în ordinea crescătoare a numărului de poze; `value` și `spread` (abaterea standard între părțile validării) între 0 și 1; `trend`: `reached`, `improving`, `flat`; `ok_train_needed`: întreg sau `null` |

Constatările sunt ordonate: `error`, apoi `warning`, apoi `info`; în cadrul aceleiași
gravități, în ordinea grupelor de mai sus, apoi după cod și `class_index`. Același dataset dă
același raport (în afară de `duration_seconds`).

Jobul ajunge `failed` doar la o eroare neașteptată. Lipsa PyTorch sau a ponderilor, fișiere
lipsă ori stricate și datele insuficiente sunt rezultate, nu erori.

#### Ponderile backbone-ului

Verificările de diversitate și estimarea folosesc WideResNet50-2 cu ponderile publicate de
`timm` (`wide_resnet50_2.tv_in1k`, licență BSD-3-Clause). Fișierul
`ml/weights/wide_resnet50_2.tv_in1k.safetensors` (275 835 296 octeți) este descărcat de
`ml/setup.ps1` de la o revizie fixată și verificat prin SHA-256; numele, adresa, mărimea și
hash-ul sunt constante în `licenta_ml/models/backbone.py`. Serverul nu accesează niciodată
rețeaua: dacă fișierul lipsește sau are alt hash, grupele care au nevoie de el sunt sărite
(`backbone_unavailable`). Hash-ul este verificat din nou la fiecare încărcare, iar fișierul se
citește doar ca `safetensors`.

#### Tipul `training` (Pasul 6)

Antrenează modelele unui proiect și le măsoară pe setul fix de test. Ce face fiecare etapă
și de ce este în `docs/antrenare.md`; aici este doar forma cererii și a răspunsului.

Parametri:

```json
{
  "seed": 1,
  "max_miss_rate_permille": null,
  "folds": 5,
  "max_epochs": 60,
  "output_dir": "projects/0f8fad5bd9cb469fa16570867728950e/models/9b2d5b4678f14f0f8d8c1f6f0e2a7c11",
  "defect_types": [ { "class_index": 1, "active": true } ],
  "images": [
    {
      "id": 1024,
      "path": "projects/0f8fad5bd9cb469fa16570867728950e/work/7c9e6679742540de944be07fc1f90ae7.png",
      "label": "defect",
      "split": "train",
      "mask_path": "projects/0f8fad5bd9cb469fa16570867728950e/masks/3f2504e04f8911d39a0c0305e82c3301.png",
      "group": 17
    }
  ]
}
```

| Câmp | Reguli |
|---|---|
| `seed` | Întreg 0–2147483647 |
| `max_miss_rate_permille` | Cheia este obligatorie; valoarea este `null` sau un întreg 0–200. `null` (ce trimite aplicația implicit): pragul este ales de regula automată („echilibrată”, mai jos). Un întreg: rata de defecte ratate acceptată la alegerea pragului (regula „limită de ratări”) |
| `folds` | Întreg 2–10 (aplicația trimite 5) |
| `max_epochs` | Întreg 1–500: limita de epoci a unei antrenări de segmentare (oprirea timpurie o poate scurta) |
| `output_dir` | Exact forma `projects/<32 hex>/models/<32 hex>`, cu litere mici; aceeași cheie de proiect ca imaginile |
| `defect_types` | 1–32 intrări; `class_index` 1–255, fără repetări |
| `images` | 1–20000 intrări; `id` întreg 1–2^63−1, fără repetări; `path` fără repetări; `mask_path` fără repetări (o mască aparține unei singure imagini) |
| `images[].path`, `.label`, `.split`, `.mask_path`, `.group` | Aceleași reguli ca la `dataset_evaluation` |

În plus, **un grup (`group`) nu poate avea imagini și în `train`, și în `test`**: setul fix de
test nu ajunge la antrenare nici printr-o copie aproape identică. Orice abatere este
`422 invalid_request` la `POST /jobs`, înainte ca jobul să existe.

**Regula pragului** (de la versiunea 0.10.0). Pragul se alege doar pe probabilitățile
out-of-fold ale meta-modelului (partea de antrenare; nimic din setul de test). O imagine este
DEFECT dacă probabilitatea ei este ≥ prag; un defect este ratat când probabilitatea lui este
strict sub prag. Candidații sunt probabilitățile pozelor cu defect.

- `max_miss_rate_permille` = `null` → regula `balanced`: candidatul care minimizează
  `missed / defect + false_rejects / ok` (rata de defecte ratate plus rata de piese bune
  respinse, pe validare). Comparația este exactă, pe întregi
  (`missed × ok + false_rejects × defect`), fără numere cu virgulă. La egalitate câștigă
  candidatul cu cele mai puține defecte ratate (direcția sigură), adică cel mai mic dintre
  pragurile egale.
- `max_miss_rate_permille` = întreg → regula `max_miss_rate`: cel mai mare prag la care
  `missed / defect ≤ max_miss_rate_permille / 1000` (neschimbată față de 0.9.0).

Etape (`stage`), în ordine: `reading_images`, `loading_models`, `patchcore_folds`,
`segformer_folds`, `unetpp_folds`, `meta_model`, `patchcore_final`, `segformer_final`,
`unetpp_final`, `testing`, `saving`. Anularea este verificată la fiecare imagine citită și la
fiecare lot de antrenare sau de predicție.

Rezultat:

```json
{
  "engine_version": "0.10.0",
  "duration_seconds": 1834.2,
  "device": "cuda",
  "seed": 1,
  "dataset": {
    "train_ok": 240, "train_defect": 64, "train_defect_annotated": 60,
    "test_ok": 60, "test_defect": 16,
    "defect_types": [ { "class_index": 1, "train": 40, "test": 10 } ]
  },
  "models": {
    "patchcore": { "file": "patchcore.safetensors", "sha256": "<64 hex>", "size": 104857600, "memory_patches": 40000 },
    "segformer": { "file": "segformer.safetensors", "sha256": "<64 hex>", "size": 15000000, "epochs": 31 },
    "unetpp": { "file": "unetpp.safetensors", "sha256": "<64 hex>", "size": 64000000, "epochs": 27 },
    "meta": { "file": "meta.json", "sha256": "<64 hex>", "size": 2048 }
  },
  "validation": {
    "folds": 5,
    "images": 304, "ok": 240, "defect": 64,
    "auroc": 0.998,
    "model_auroc": { "patchcore": 0.97, "segformer": 0.985, "unetpp": 0.99 },
    "threshold_rule": "balanced",
    "max_miss_rate_permille": null,
    "threshold": 0.37,
    "missed": 0,
    "false_rejects": 5,
    "balanced": { "threshold": 0.37, "missed": 0, "false_rejects": 5 },
    "tradeoff": [
      { "max_miss_rate_permille": 0, "threshold": 0.37, "missed": 0, "false_rejects": 5 },
      { "max_miss_rate_permille": 5, "threshold": 0.37, "missed": 0, "false_rejects": 5 },
      { "max_miss_rate_permille": 10, "threshold": 0.37, "missed": 0, "false_rejects": 5 },
      { "max_miss_rate_permille": 20, "threshold": 0.52, "missed": 1, "false_rejects": 3 },
      { "max_miss_rate_permille": 30, "threshold": 0.52, "missed": 1, "false_rejects": 3 },
      { "max_miss_rate_permille": 50, "threshold": 0.71, "missed": 3, "false_rejects": 1 },
      { "max_miss_rate_permille": 100, "threshold": 0.83, "missed": 6, "false_rejects": 0 }
    ]
  },
  "test": {
    "images": 76, "ok": 60, "defect": 16,
    "true_positives": 16, "false_negatives": 0, "false_positives": 1, "true_negatives": 59,
    "confidence_level": 0.95,
    "accuracy": { "value": 0.9868, "low": 0.9289, "high": 0.9997 },
    "miss_rate": { "value": 0.0, "low": 0.0, "high": 0.2059 },
    "false_reject_rate": { "value": 0.0167, "low": 0.0004, "high": 0.0894 },
    "auroc": 0.999,
    "model_auroc": { "patchcore": 0.98, "segformer": 0.99, "unetpp": 0.99 },
    "false_negative_ids": [],
    "false_positive_ids": [ 2231 ],
    "defect_types": [
      { "class_index": 1, "images": 10, "detected": 10, "type_correct": 9, "iou": 0.61 }
    ]
  }
}
```

| Câmp | Conținut |
|---|---|
| `device` | `cuda` sau `cpu` |
| `dataset` | Ce a folosit efectiv jobul. `train_defect_annotated`: pozele cu defect din antrenare care au mască. `defect_types`: câte o intrare pentru fiecare tip **activ**, în ordinea `class_index`; numără pozele a căror mască îl conține |
| `models.*.file` | Numele fix al fișierului din `output_dir` (`patchcore.safetensors`, `segformer.safetensors`, `unetpp.safetensors`, `meta.json`); `sha256` cu litere mici; `size` 1–2147483648 |
| `models.patchcore.memory_patches` | Mărimea băncii de memorie (întreg ≥ 1) |
| `models.segformer.epochs`, `models.unetpp.epochs` | Epoca păstrată a rețelei finale: cea mai bună pe bucata ei de validare (1–`max_epochs`) |
| `validation` | Predicțiile out-of-fold pe partea de antrenare. `auroc` și `model_auroc.*`: între 0 și 1. `threshold_rule`: regula care a ales pragul, `"balanced"` când parametrul `max_miss_rate_permille` a fost `null`, altfel `"max_miss_rate"`. `max_miss_rate_permille`: parametrul jobului, neschimbat (întreg 0–200 sau `null`; `null` exact când regula este `"balanced"`). `threshold`: pragul folosit de model, între 0 și 1, nerotunjit (o imagine este DEFECT dacă probabilitatea ei este ≥ prag). `missed` (0–`defect`), `false_rejects` (0–`ok`): numărul de poze de validare greșite la acest prag |
| `validation.balanced` | Mereu prezent: `{ "threshold", "missed", "false_rejects" }`, ce dă regula `balanced` pe aceleași predicții out-of-fold (aceleași tipuri și limite ca valorile de mai sus; `threshold` nerotunjit). Când `threshold_rule` este `"balanced"`, cele trei valori sunt exact `validation.threshold`, `.missed`, `.false_rejects`; când este `"max_miss_rate"`, arată ce prag ar fi ales regula automată |
| `validation.tradeoff` | Ce ar fi dat regula `max_miss_rate` la mai multe rate admise, pe aceleași predicții out-of-fold (nimic din setul de test): câte un rând pentru ratele 0, 5, 10, 20, 30, 50, 100 ‰, crescător. Rata jobului este adăugată (fiecare rată o singură dată) doar când `threshold_rule` este `"max_miss_rate"`; atunci rândul ei este identic cu `threshold`, `missed`, `false_rejects` de mai sus. Cu regula `"balanced"` sunt exact cele 7 rânduri și niciunul nu este obligat să coincidă cu pragul folosit. `threshold` nerotunjit, ca `validation.threshold`. Pe măsură ce rata crește, `threshold` și `missed` nu scad, iar `false_rejects` nu crește |
| `test` | Măsurat o singură dată, pe setul fix de test. `images = ok + defect`; `true_positives + false_negatives = defect`; `false_positives + true_negatives = ok` (pozitiv = DEFECT) |
| `test.accuracy`, `.miss_rate`, `.false_reject_rate` | Proporția și intervalul ei Clopper–Pearson la nivelul `confidence_level` (mereu 0,95); `low ≤ value ≤ high`, toate între 0 și 1. `miss_rate` = `false_negatives / defect`; `false_reject_rate` = `false_positives / ok` |
| `test.auroc`, `test.model_auroc.*` | Între 0 și 1 (testul are mereu ambele clase: altfel jobul nu pornește) |
| `test.false_negative_ids`, `.false_positive_ids` | Id-urile pozelor de test greșite, crescător, cel mult 200 fiecare (numărul total este în matricea de confuzie) |
| `test.defect_types` | Câte o intrare pentru fiecare tip activ, în ordinea `class_index`. `images`: pozele de test a căror mască îl conține; `detected`: câte dintre ele au fost declarate DEFECT; `type_correct`: la câte dintre cele detectate tipul prezis este unul dintre tipurile din mască; `iou`: intersecție / reuniune pe pixeli peste pozele de test, între 0 și 1, sau `null` dacă reuniunea este goală |

Același seed și aceleași date dau aceleași părți și aceeași ordine a datelor; pe placa video
numerele pot diferi ușor de la o rulare la alta.

Jobul ajunge `failed` cu unul dintre codurile de mai jos în `error.code` (aceste coduri apar
doar în obiectul `Job`, nu ca răspunsuri HTTP):

| `error.code` | Când |
|---|---|
| `not_enough_data` | Datele nu îndeplinesc condițiile minime din `docs/antrenare.md` |
| `dataset_unreadable` | O imagine sau o mască lipsește ori nu este fișierul așteptat |
| `torch_unavailable` | PyTorch nu este instalat sau nu se poate încărca |
| `weights_unavailable` | Lipsește sau nu se potrivește un fișier de ponderi preantrenate |
| `out_of_memory` | Memoria plăcii video (sau a calculatorului) nu a ajuns; sunt recunoscute și erorile simple de alocare ale PyTorch, pe Windows și pe Linux |
| `output_unavailable` | Folderul de ieșire există deja sau nu poate fi scris |
| `internal_error` | Orice altceva |

La eșec sau anulare serverul șterge ce a scris în `output_dir`, inclusiv folderul. O singură
excepție: o anulare sosită după ce toate cele patru fișiere au fost scrise, dar înainte ca
jobul să fie marcat reușit, dă `cancelled` cu folderul rămas pe disc; aplicația îl șterge ea
(o face la orice antrenare care nu ajunge înregistrată în bază).

#### Tipul `model_evaluation` (Pasul 8)

Măsoară din nou un model păstrat pe o listă de poze de test, cu exact codul cu care jobul
`training` își măsoară modelul în etapa `testing` (`measure_test` din `training/pipeline.py`):
pentru același model și aceleași poze numerele sunt identice cu cele din raportul antrenării.
Aplicația îl folosește la re-antrenare, ca să măsoare Champion-ul pe setul fix de test de acum
(`docs/feedback.md`). Nu scrie nimic pe disc.

Parametri:

```json
{
  "model_dir": "projects/0f8fad5bd9cb469fa16570867728950e/models/9b2d5b4678f14f0f8d8c1f6f0e2a7c11",
  "sha256": { "patchcore": "<64 hex>", "segformer": "<64 hex>", "unetpp": "<64 hex>", "meta": "<64 hex>" },
  "defect_types": [ { "class_index": 1, "active": true } ],
  "images": [
    {
      "id": 1024,
      "path": "projects/0f8fad5bd9cb469fa16570867728950e/work/7c9e6679742540de944be07fc1f90ae7.png",
      "label": "defect",
      "split": "test",
      "mask_path": "projects/0f8fad5bd9cb469fa16570867728950e/masks/3f2504e04f8911d39a0c0305e82c3301.png",
      "group": 17
    }
  ]
}
```

| Câmp | Reguli |
|---|---|
| `model_dir`, `sha256` | Ca la `POST /inference/sessions`: forma `projects/<32 hex>/models/<32 hex>`, cu litere mici, și cele patru hash-uri de 64 de cifre hexazecimale mici, nimic în plus |
| `defect_types`, `images` | Aceleași reguli ca la `training` (1–32 de tipuri; 1–20000 de poze; `id`, `path` și `mask_path` fără repetări; `mask_path` doar la `defect`; `group` obligatoriu) |
| `images[].split` | Mereu `test`: o poză cu `train` este respinsă |
| `images[].label` | Lista are cel puțin o poză `ok` și una `defect` |
| Proiectul | `model_dir` și toate căile imaginilor și măștilor au aceeași cheie de proiect |

Orice abatere este `422 invalid_request` la `POST /jobs`, înainte ca jobul să existe. Tipurile
`active` din `defect_types` trebuie să fie exact cele ale modelului (`classes` din
`POST /inference/sessions`); altfel numerele nu ar avea sens și jobul eșuează cu
`model_unavailable`.

Etape (`stage`), în ordine: `loading_models` (primele 5% din progres), `testing`. Anularea este
verificată la fiecare imagine citită și la fiecare lot de predicție.

Rezultat:

```json
{
  "engine_version": "0.10.0",
  "duration_seconds": 4.2,
  "device": "cuda",
  "test": { "images": 76, "ok": 60, "defect": 16, "true_positives": 16, "...": "..." }
}
```

`test` are exact forma și regulile obiectului `test` din rezultatul jobului `training`
(matricea de confuzie, intervalele Clopper–Pearson, AUROC, id-urile greșite, tipurile de
defecte).

Jobul ajunge `failed` cu unul dintre codurile de mai jos în `error.code`:

| `error.code` | Când |
|---|---|
| `model_unavailable` | Un fișier al modelului lipsește, nu are SHA-256-ul primit sau are conținut invalid; sau tipurile active nu sunt ale modelului |
| `dataset_unreadable` | O imagine sau o mască lipsește ori nu este fișierul așteptat |
| `torch_unavailable` | PyTorch nu este instalat sau nu se poate încărca |
| `out_of_memory` | Memoria plăcii video (sau a calculatorului) nu a ajuns |
| `internal_error` | Orice altceva |

Ponderile se încarcă doar din `safetensors`, după compararea SHA-256 (`load_bundle`, ca la
inferență). Ca orice job, nu rulează cât există o sesiune de inspecție (`409 gpu_busy`), și
invers. La sfârșit, cu sau fără eroare, modelul iese de pe placa video și memoria ei este
eliberată.

#### Ponderile preantrenate ale rețelelor de segmentare

SegFormer (MiT-B0) și encoderul U-Net++ pornesc de la ponderi preantrenate pe ImageNet,
păstrate în `ml/weights/` lângă cele ale backbone-ului și descărcate de `ml/setup.ps1` la fel:
de la o revizie fixată, cu mărimea și SHA-256 verificate. Numele, adresa, mărimea, hash-ul și
licența fiecărui fișier sunt constante în `licenta_ml/models/pretrained.py`. Fără ele jobul
`training` eșuează cu `weights_unavailable`; serverul nu le descarcă niciodată singur.

## Inferența (Pasul 7)

O **sesiune de inspecție** este un model încărcat în memoria plăcii video (sau pe procesor,
fără placă), gata de predicții. Există cel mult una. Codul este în `ml/licenta_ml/inference/`;
încărcarea și predicția sunt cele de la evaluarea pe test a antrenării (`load_bundle` și
`Bundle.predict` din `training/artifacts.py`), deci o poză primește aici exact rezultatul pe
care l-ar fi primit acolo.

Reguli:

- O sesiune și un job nu există în același timp: `POST /inference/sessions` cât un job este
  activ și `POST /jobs` cât există o sesiune dau `409 gpu_busy`. Verificarea și ocuparea se fac
  sub același lacăt cu pornirea unui job (fără fereastră între ele).
- Cererile unei sesiuni sunt executate pe rând (un lacăt al sesiunii); închiderea așteaptă
  predicția în curs.
- Serverul primește **doar copii de lucru**: PNG, exact 512×512, 8 biți pe canal (RGB, RGBA
  sau gri; transformat în RGB), cel mult 8 MiB. Sunt decodate efectiv; orice altceva este
  `422 invalid_image`. Aplicația face copia de lucru (`docs/inspectie.md`).
- La oprirea serverului sesiunea este închisă și memoria plăcii eliberată.
- PyTorch este importat abia la prima sesiune, nu la pornirea serverului.

### `POST /inference/sessions`

```json
{
  "model_dir": "projects/0f…32 hex/models/7a…32 hex",
  "sha256": { "patchcore": "…64 hex", "segformer": "…", "unetpp": "…", "meta": "…" }
}
```

Verifică SHA-256 al celor patru fișiere, încarcă modelul și îl încălzește cu o predicție pe o
imagine neagră. O sesiune existentă este închisă întâi (și rămâne închisă dacă încărcarea celei
noi eșuează). Poate dura zeci de secunde la prima încărcare (importul PyTorch).

Termen: dacă încărcarea și încălzirea se termină la mai mult de 150 s de la intrarea în
`open` (inclusiv așteptarea lacătului sesiunii), serverul închide modelul, eliberează placa
video și răspunde `504 load_timeout`, nu o sesiune. Motivul: aplicația renunță la 180 s, deci o
sesiune terminată după aceea ar rămâne necunoscută și ar ține placa video (`409 gpu_busy` la
orice job).

Răspuns `201`:

```json
{
  "session_id": "32 hex",
  "device": "cuda",
  "classes": [1, 2],
  "threshold": 0.8956,
  "load_ms": 2140,
  "warmup_ms": 380
}
```

`classes`: `ClassIndex`-urile tipurilor de defecte pe care le cunoaște modelul. Erori:
`409 gpu_busy`, `422 invalid_request`, `422 model_unavailable` (fișier lipsă, hash diferit,
conținut invalid, cale respinsă), `503 pytorch_unavailable`, `507 out_of_memory`,
`503 shutting_down`, `504 load_timeout`.
`model_dir` și hash-urile sunt verificate ca formă înainte de orice (cale de forma
`projects/<32 hex>/models/<32 hex>`, patru hash-uri de 64 de cifre hexazecimale mici, nimic în
plus), altfel `422 invalid_request`. Cât o încărcare este în curs, `/health` încă are
`inference_session_id` `null`.

### `POST /inference/sessions/{id}/predict`

Două forme ale cererii:

- `Content-Type: application/json`, `{ "path": "projects/…/inspections/….png" }` — o copie de
  lucru de sub rădăcina de date (regulile de cale de mai sus);
- `Content-Type: image/png`, corpul fiind fișierul PNG (cadru de cameră).

Răspuns `200`:

```json
{
  "is_defect": true,
  "defect_probability": 0.9731,
  "threshold": 0.8956,
  "defect_type": 2,
  "scores": { "patchcore": 31.42, "segformer": 0.998, "unetpp": 0.991 },
  "defect_pixels": 1840,
  "mask_png": "iVBORw0KGgo…",
  "inference_ms": 46
}
```

- `is_defect` este exact `defect_probability >= threshold`.
- `defect_type`: `ClassIndex`-ul tipului cu cea mai mare arie prezisă, doar la verdict DEFECT;
  `null` la OK sau când niciun pixel nu este marcat.
- `defect_pixels`: numărul de pixeli diferiți de fond din harta comună a celor două segmentări,
  combinate după regula scrisă în `meta.json` al modelului (`segmentation_fusion`): modelele de la
  versiunea 0.9 folosesc `class_networks` (fiecare tip ascultă doar de rețelele alese pentru el
  la antrenare, `fusion_networks`; detalii în `docs/antrenare.md`); modelele mai vechi rămân pe
  `mean_probability` (media celor două rețele) și dau exact harta de dinainte. Verdictul și
  probabilitatea nu depind de această regulă.
- `mask_png`: harta (PNG cu un canal de 8 biți, 512×512, valoarea = `ClassIndex`, 0 fond), în
  base64; `null` când `defect_pixels` este 0. Este întoarsă oricare ar fi verdictul.
- `inference_ms`: doar calculul modelelor (fără citirea și decodarea imaginii).

Precizări de implementare:

- O cale cu forma respinsă (regulile de cale de mai sus, și o legătură care duce în afara
  rădăcinii) este `invalid_path`; un fișier care lipsește, este un folder, depășește 8 MiB sau
  nu este un PNG valid este `invalid_image`. Corpul JSON are cel mult 4 KiB și doar câmpul
  `path` (altfel `invalid_request`); un corp `image/png` peste 8 MiB este `invalid_image`, iar
  unul peste limita de corp a serverului este `413`.
- „8 biți” înseamnă antetul PNG (adâncime 8, tip gri, RGB sau RGBA): un PNG pe 16 biți, cu paletă
  sau gri cu transparență este `invalid_image`. Dimensiunea se citește din antet înaintea
  decodării, deci un PNG declarat uriaș nu este decodat niciodată.
- Un identificator care nu are 32 de cifre hexazecimale mici este tratat ca necunoscut
  (`404 session_not_found`), fără alt mesaj.
- Ordinea verificărilor: forma identificatorului (`404`), apoi `Content-Type` (`415`), apoi
  existența sesiunii (`404`), apoi citirea imaginii.
- `load_ms` este timpul de la primirea cererii până la modelul încărcat (include importul
  PyTorch la prima sesiune), `warmup_ms` doar predicția de încălzire. Un prag, o probabilitate
  și scorurile sunt întoarse cu toate cifrele (nerotunjite), ca `defect_probability >= threshold`
  să fie exact.
- Aceeași imagine dă exact același rezultat prin cale și prin corp, și prin `Bundle.predict`
  cu o singură imagine. Evaluarea pe test de la antrenare prezice cele 8 poze într-un singur lot;
  față de ea rezultatul diferă cel mult în ultimele cifre ale calculelor în virgulă mobilă pe 32
  de biți (măsurat: 1e-7), niciodată în verdict sau în harta de defecte.

Erori: `404 session_not_found` (identificator necunoscut: sesiunea a fost închisă sau serverul
a repornit), `422 invalid_image`, `422 invalid_path`, `422 invalid_request`,
`415 unsupported_media_type`, `507 out_of_memory`, `500 internal_error`.

### `DELETE /inference/sessions/{id}`

Închide sesiunea și eliberează memoria plăcii. Răspuns `200`: `{ "closed": true }`. O sesiune
necunoscută: `404 session_not_found`.

### `GET /health`

Are în plus câmpul `inference_session_id` (`null` fără sesiune).

### Coduri de eroare noi

| Stare | `code` | Când |
|---|---|---|
| 404 | `session_not_found` | Sesiune de inspecție necunoscută |
| 415 | `unsupported_media_type` | `predict` cu alt `Content-Type` decât cele două |
| 422 | `invalid_image` | Imaginea nu este o copie de lucru validă |
| 422 | `model_unavailable` | Modelul nu poate fi încărcat |
| 503 | `pytorch_unavailable` | PyTorch nu este instalat |
| 504 | `load_timeout` | Încărcarea modelului a durat peste 150 s (aplicația renunță la 180 s); sesiunea nu este păstrată |
| 507 | `out_of_memory` | Memorie insuficientă (placă video sau calculator) |

### Partea C#

`IMlClient` primește `OpenInferenceAsync(modelDir, MlModelHashes, ct)` (limită de timp 180 s),
`PredictPathAsync(sessionId, relativePath, ct)`, `PredictImageAsync(sessionId, ReadOnlyMemory<byte>
png, ct)` (60 s, corpul nu este copiat) și `CloseInferenceAsync(sessionId, ct)` (15 s); tipurile
sunt `MlInferenceSession`, `MlPrediction` (cu `MlModelScores`) și `MlModelHashes`. `MlHealth`
primește `InferenceSessionId`. `MlErrorKind` primește `SessionNotFound`, `InvalidImage`,
`ModelUnavailable`, `TorchUnavailable` și `OutOfMemory`; `gpu_busy` rămâne `Busy`, iar
`load_timeout` este `Timeout`.
`OpenInferenceAsync` nu este întreruptibilă după trimitere (ca un job): la anulare, sesiunea
rezultată este închisă și se aruncă `OperationCanceledException`, ca să nu rămână o sesiune
necunoscută care ține placa video. Tot ce vine de la server este verificat înainte de
a fi folosit (identificator de 32 hex, numere finite, câmpuri obligatorii, probabilitate și prag în
[0, 1], `is_defect` egal cu `probabilitate >= prag`, tip de defect doar la verdict DEFECT cu pixeli
marcați, `mask_png` base64 valid de PNG de cel mult 1 MiB și prezent exact când `defect_pixels` este
mai mare ca 0); orice abatere este `MlErrorKind.InvalidResponse`.

## Pasul 8

Re-antrenarea folosește jobul `training` și jobul `model_evaluation` (vezi „Tipul `model_evaluation` (Pasul 8)”); decizia de promovare o ia baza de date, nu serverul ML (`docs/feedback.md`).

## Limite cunoscute

- **Disponibilitate față de alt cont de pe același calculator.** Portul este pe `127.0.0.1`,
  deci orice proces local se poate conecta la el. Fără token nu poate citi și nu poate porni
  nimic, dar poate ține ocupate cele 64 de conexiuni deschizând mereu altele noi; cât durează
  asta, aplicația primește `503` și vede serverul ca indisponibil. Conexiunile fără cerere
  sunt închise după 5 secunde, deci atacul trebuie întreținut activ. Nu există apărare
  completă la acest nivel; același cont poate oricum ocupa procesorul, memoria sau placa
  video a calculatorului.
- **Clientul nu verifică identitatea serverului** dincolo de portul citit de pe ieșirea
  standard a procesului pornit de el. Cât trăiește procesul, portul este al lui (legare
  exclusivă). Dacă procesul moare între două cereri, portul devine liber; un alt proces care
  l-ar ocupa exact atunci ar primi o cerere cu token-ul vechi (inutil: procesul lui a murit)
  și ar putea răspunde în locul serverului. Fereastra este de ordinul milisecundelor: aplicația
  observă ieșirea procesului și nu mai folosește acel port.
- **Un `413` la un corp trimis pe bucăți** poate ajunge la client ca o conexiune întreruptă,
  nu ca răspuns: serverul închide conexiunea cât clientul încă trimite. Clientul C# îl vede
  atunci ca server indisponibil.
- **Rădăcina de date** este doar transmisă serverului la acest pas; nimic nu este scris în ea.
  Crearea ei cu drepturi restrânse este cerință a Pasului 4 (`docs/plan.md`).

## Partea C# (`Licenta.Core/Ml`)

| Tip | Rol |
|---|---|
| `IMlServerHost` / `MlServerHost` | Ciclul de viață al procesului: stări, pornire la cerere, „motive” (`IMlServerLease`), temporizatorul de inactivitate, repornirea la cădere |
| `IMlServerLauncher` / `ProcessMlServerLauncher` | Pornește efectiv procesul: token, variabile de mediu, citirea portului, primul `/health`, Job Object, oprirea arborelui de procese |
| `IMlClient` / `MlClient` | Câte o metodă per endpoint; ia un „motiv” de la `IMlServerHost` înaintea fiecărei cereri |
| `MlHttpChannel` | Singurul loc care trimite HTTP: antetul cu token, limite de timp și de mărime, transformarea erorilor în `MlServerException` |
| `MlContracts.cs` | Tipurile din acest document (`MlHealth`, `MlGpuInfo`, `MlJob`, `MlEnvironmentReport`) |

Erorile ajung la view-model-uri ca `MlServerException`, cu un `MlErrorKind` (mediu neinstalat,
pornire eșuată, prea multe căderi, server care nu răspunde, GPU ocupat, cerere respinsă,
răspuns invalid). Mesajul afișat utilizatorului este ales după `MlErrorKind`, din resurse;
textul primit de la server merge doar în log.
