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
  "server_version": "0.3.0",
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
| `error` | `{ "code", "message" }`, doar în starea `failed`; aceleași reguli ca la erorile HTTP |

Stările `succeeded`, `failed` și `cancelled` sunt finale. Serverul ține minte ultimele 20 de
joburi terminate; cele mai vechi răspund `404 job_not_found`. Joburile nu supraviețuiesc
opririi procesului: ce trebuie păstrat este scris de aplicație în baza de date.

| Cerere | Răspuns |
|---|---|
| `POST /jobs` cu `{ "kind": "...", "params": { ... } }` | `202` și obiectul `Job`. `409 gpu_busy` dacă există un job activ; `422 unknown_job_kind`; `422 invalid_request` dacă `params` nu se potrivește tipului |
| `GET /jobs/{id}` | `200` și obiectul `Job`; `404 job_not_found` |
| `GET /jobs` | `200` și `{ "jobs": [ ... ] }`, cele mai noi întâi |
| `DELETE /jobs/{id}` | Cere anularea. `202` și obiectul `Job` dacă jobul era activ (starea devine `cancelled` când firul se oprește efectiv); `200` și obiectul `Job` neschimbat dacă era deja terminat; `404 job_not_found` |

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

## Endpoint-uri planificate pentru pașii 5–8

Fixate aici ca formă, pentru ca sistemul de joburi și clientul să nu trebuiască refăcute.
Câmpurile exacte ale parametrilor și rezultatelor se completează la pasul respectiv, în acest
fișier, înainte de cod. Pasul 4 (proiecte, import, Brush) nu are nevoie de server: imaginile
sunt prelucrate de aplicație.

| Pas | Cerere | Rol |
|---|---|---|
| 5 | `POST /jobs`, `kind: "dataset_evaluation"` | Evaluarea datasetului unui proiect. Parametri: lista imaginilor (cale relativă, etichetă, parte antrenare / test, cale mască) și pragurile proiectului. Rezultat: scor 0–100, verdict, recomandări, imagini problematice |
| 6 | `POST /jobs`, `kind: "training"` | Antrenarea inițială. Parametri: imaginile, tipurile de defecte, folderul de ieșire (relativ), seed, ținta de defecte ratate. Rezultat: metricile pe setul fix de test, căile și SHA-256 ale ponderilor |
| 7 | `POST /inference/sessions` | Încarcă modelul Champion al unui proiect în VRAM și îl încălzește. `409 gpu_busy` dacă rulează un job. Răspuns: `session_id` |
| 7 | `POST /inference/sessions/{id}/predict` | O imagine: fie `{ "path": "..." }`, fie corp `image/png` / `image/jpeg` (cameră). Răspuns: verdict, tipul defectului, scoruri, masca (PNG, base64), timpul de calcul |
| 7 | `DELETE /inference/sessions/{id}` | Eliberează modelul din VRAM |
| 8 | `POST /jobs`, `kind: "retraining"` | Antrenează un Challenger și îl compară cu Championul pe același set fix de test. Rezultat: metricile ambelor modele și decizia de promovare |

Reguli care se aplică deja acestor endpoint-uri:

- O sesiune de inspecție și un job nu există în același timp (`409 gpu_busy` în ambele sensuri).
- Orice imagine primită este verificată: format real (PNG / JPEG / BMP decodate efectiv, nu
  după extensie), dimensiuni maxime, limita de corp de mai sus.
- Ponderile se încarcă doar din `safetensors`, din interiorul rădăcinii de date, după
  compararea SHA-256 cu valoarea primită de la aplicație (care o are din baza de date).
- Setul fix de test este marcat de aplicație în parametrii jobului; serverul refuză un job de
  antrenare în care aceeași imagine apare și la antrenare, și la test.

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
