---
name: harta-proiect
description: Harta proiectului Licenta — unde se află fiecare fișier și ce fișier trebuie modificat pentru o anumită cerință. Folosește-l înainte de a căuta sau citi cod, ori de câte ori utilizatorul cere să schimbi, să adaugi sau să repari ceva în aplicație (login, bază de date, interfață WPF, server Python, modele, dataset, inspecție, feedback), ca să mergi direct la fișierul corect fără să recitești tot proiectul.
---

# Harta proiectului Licenta

Starea curentă a pașilor este în `memory.md`; regulile de lucru și de calitate sunt în
`CLAUDE.md`. Acest fișier răspunde doar la „unde este” și „ce modific”.

**Regulă de întreținere:** la finalul fiecărui pas, orice fișier nou, mutat sau șters se
trece aici. Dacă harta și codul nu se potrivesc, codul are dreptate și harta se corectează.

## Structura repo-ului

| Cale | Ce conține |
|---|---|
| `start.bat` | Pornește aplicația cu dublu clic: build Release al proiectului `Licenta`, apoi `Licenta\bin\Release\net10.0-windows\Licenta.exe`; nu atinge baza de date |
| `Licenta.slnx` | Soluția .NET: `Licenta`, `Licenta.Core`, `Licenta.Tests` |
| `Directory.Build.props` | Opțiuni comune de compilare: avertismente ca erori, analizoare, verificarea vulnerabilităților |
| `Directory.Packages.props` | **Toate** versiunile pachetelor NuGet, într-un singur loc |
| `Licenta/` | Aplicația WPF (`net10.0-windows`): ferestre, pagini, servicii de interfață, resurse, pornire |
| `Licenta.Core/` | Servicii, view-model-uri și acces la date, fără WPF (`net10.0`) |
| `Licenta.Tests/` | Teste xUnit, unitare și de integrare |
| `db/` | Migrări SQL, script de instalare, unelte pentru administratorul bazei |
| `ml/` | Serverul Python de ML: pachetul `licenta_ml`, testele lui, mediul virtual (`.venv`, ignorat de git) |
| `docs/plan.md` | Specificația fiecărui pas și deciziile de arhitectură |
| `docs/auth.md` | Proiectarea autentificării și contractul SQL ↔ C# |
| `docs/api.md` | Contractul dintre aplicație și serverul ML: pornirea procesului, token, endpoint-uri, erori, joburi |
| `docs/dataset.md` | Proiecte și dataset: tabele, proceduri, coduri de stare, unde stau fișierele pe disc, copia de lucru, setul fix de test |
| `docs/evaluare-dataset.md` | Evaluarea datasetului: verificările și codurile lor, praguri, scor și verdict, ștampila datasetului, tabelul și procedurile din migrarea 004, poarta antrenării |
| `docs/antrenare.md` | Antrenarea: ce vede fiecare model, drumul unui job, rețeta, pragul, fișierele unui model, tabelele și procedurile din migrările 005, 006 (lease-ul unei rulări) și 010 (regula automată a pragului, `_Complete` trimis din nou), partea C#, „O antrenare nu este oprită de nicio limită de timp” |
| `docs/inspectie.md` | Inspecția și istoricul: deciziile pasului, fișierele pe disc, tabelul `Inspections` și procedurile din migrarea 007, ce face serviciul, paginile Inspection și History |
| `docs/feedback.md` | Feedback-ul și re-antrenarea: deciziile pasului, fișierele pe disc, tabelele `FeedbackItems` și `Retrainings` și procedurile din migrarea 009, **retragerea unui feedback** (migrarea 011: cine, până când, ce se șterge), jobul `model_evaluation`, ce fac `IFeedbackService` și `IRetrainingService`, cardurile din paginile Inspection și Training, pornirea automată |
| `docs/camera-retea.md` | Camerele de rețea (RTSP) și locale (Pașii 9 și 9b): deciziile, numele și limita de 16 camere, regulile adresei, fișierul criptat de pe disc, cine ce poate, deschiderea, reconectarea și pierderea camerei, ce ajunge în log, limitele acceptate, cum se probează fără o cameră IP |
| `docs/flux-aplicatie.md` | Schema completă a aplicației (Mermaid) |
| `docs/analize/` | Date adunate după antrenări reale, câte un folder pe rulare (`<data>-<proiect>-…/note.md`: rezultate, diagnostic pe fiecare poză, telemetrie, întrebări pentru analiză; alături rapoartele, `meta.json`, CSV-urile și scripturile care le-au produs). Nu este cod al aplicației |
| `tools/test-sql.sh` | Pornește SQL Server Express de test în container (doar în cloud) |
| `tools/test-sql.ps1` | Pregătește o instanță LocalDB pentru testele de integrare pe Windows |
| `tools/check-mermaid/` | Verifică randarea diagramelor Mermaid dintr-un fișier Markdown |
| `tools/rtsp-test/` | Probe pentru camera de rețea, doar pe `127.0.0.1`: `server.py` (server RTSP minim, cu opțiuni pentru parolă, conexiune închisă, flux care tace) și `probe/` (program care conduce `OpenCvCameraService` real pe acel server; nu face parte din `Licenta.slnx`); `README.md` |
| `.claude/skills/pas/` | Protocolul de executare a unui pas („fă pasul N”) |
| `CLAUDE.md` | Reguli de lucru, securitate, performanță, comenzi |
| `memory.md` | La ce pas suntem, decizii, ce e de verificat pe Windows |

## Baza de date (`db/`)

| Fișier | Rol |
|---|---|
| `migrations/001_auth.sql` | Autentificare: tabele, proceduri, permisiuni |
| `migrations/002_users_admin.sql` | Administrarea utilizatorilor (listă, activare, resetare parolă, deblocare) și preferințele per utilizator |
| `migrations/003_projects_dataset.sql` | Proiecte, tipuri de defecte, imagini, adnotări (contract: `docs/dataset.md`) |
| `migrations/004_dataset_evaluation.sql` | Pragurile proiectului, ștampila datasetului, evaluările păstrate (contract: `docs/evaluare-dataset.md`) |
| `migrations/005_training.sql` | Antrenări și modele: `TrainingRuns`, `Models`, poarta antrenării, Champion / Challenger (contract: `docs/antrenare.md`) |
| `migrations/006_training_lease.sql` | Lease-ul unei rulări: coloanele `LeaseHash` și `HeartbeatAt`, `usp_TrainingRuns_Heartbeat` (fără sesiune; doar cât contul pornitor este Admin activ), `_Start` refuză cu 7 cât o rulare este vie, `_List` în două instrucțiuni, cu `IsLive` |
| `migrations/007_inspections.sql` | Inspecții: tabelul `Inspections`, `internal.usp_Session_RequireUser` (orice utilizator activ, nu doar Admin), `usp_Inspection_Projects_List`, `usp_Inspection_Champion_Get`, `usp_Inspections_Add` (doar pentru Champion; păstrează cele mai noi 10 000 pe proiect și întoarce rândurile șterse), `usp_Inspections_List`; re-creează `usp_Projects_SetRoi` (contract: `docs/inspectie.md`) |
| `migrations/008_inspection_auto_record.sql` | Intervalul de înregistrare automată al camerei, păstrat pe proiect: coloana `Projects.AutoRecordSeconds` (0–3600), `usp_Inspection_AutoRecord_Set` (orice utilizator activ); rescrie `usp_Inspection_Projects_List`, care întoarce și coloana |
| `migrations/009_feedback_retraining.sql` | Feedback și re-antrenare: coloana `Projects.RetrainThreshold` (0–10000, implicit 50), tabelele `FeedbackItems` și `Retrainings`, `internal.ufn_HammingDistance` (distanța dintre două amprente), `internal.ufn_TestSetStamp` (amprenta setului de test), `usp_Feedback_Add` (orice utilizator activ; scrie poza în `Images` mereu cu `Split = 'train'`), `usp_Retraining_Queue_List`, `usp_Retraining_SetThreshold`, `usp_Retraining_Begin`, `usp_Retraining_Finish`, `usp_Retraining_Complete` (**regula de promovare**, într-o tranzacție), `usp_Retraining_List` |
| `migrations/010_threshold_rule_complete_repeat.sql` | `TrainingRuns.MaxMissRatePermille` devine opțională (`NULL` = regula automată a pragului); recreează `usp_TrainingRuns_Start`, `_List` și `_Complete`; **un `_Complete` trimis din nou cu aceleași valori este recunoscut** (0 cu modelul existent, fără nicio scriere). Textul curent al celor trei proceduri este aici |
| `migrations/011_feedback_undo.sql` | Retragerea unui feedback dat din greșeală: tabela `FeedbackUndos` (cine a retras ce, cu cheile fișierelor pozei scoase; cele mai noi 1 000 de rânduri pe proiect) și `usp_Feedback_Undo` (numește feedback-ul: `@FeedbackId` + `@InspectionId`; cel care a dat feedback-ul sau un Admin; doar cât poza nu a fost luată de o re-antrenare, nicio antrenare reușită nu a pornit de la feedback încoace și nu rulează nimic pe proiect; șterge poza adăugată de acel feedback cu adnotarea ei, niciodată o poză de test; o retragere trimisă din nou este același succes, fără scriere; stările 5, 7 și 8); rescrie `usp_Feedback_Add` ca starea 3 să întoarcă `FeedbackId` al feedback-ului existent și `usp_Retraining_Queue_List` ca numărarea cozii să citească un singur index (fără deadlock cu o retragere) |
| `migrations/012_remembered_login.sql` | Login păstrat pe calculator: `dbo.RememberedLogins` (doar SHA-256 al token-ului, cel mult 10 pe cont), `internal.tvf_ValidRememberedLogin` (cont activ, parolă neschimbată de la creare, folosit în ultimele 90 de zile), `usp_Remember_Create` (pentru contul unei sesiuni valide), `usp_Remember_Resume` (sesiune nouă fără parolă, audit `SessionResumed`), `usp_Remember_Forget`; triggerul `trg_Users_EndRememberedLogins` le șterge la dezactivare și la schimbarea parolei; ordinea blocărilor: rândul `LoginThrottle`, apoi `Users` |
| `setup.ps1` | Creează baza, aplică migrările lipsă; `-Reset` o șterge întâi |
| `tools/unlock-user.sql` | Scoate un nume din pauză; rulat manual de administratorul bazei |
| `README.md` | Cum se folosesc scripturile |

Baza: `LicentaDb` pe `localhost\SQLEXPRESS`, autentificare Windows. Aplicația are doar
EXECUTE pe schema `app`.

În `001_auth.sql`, în ordine: tabelele (`SchemaVersion`, `AuthSettings`, `Users`,
`LoginThrottle`, `AuthAttempts`, `Sessions`, `AuthAudit`), funcțiile de validare din
`internal`, saltul fals, sesiunea validă (`tvf_ValidSession`), limitarea încercărilor
(`usp_Throttle_*`), apoi procedurile din `app`: `usp_App_GetState`, `usp_Auth_Begin`,
`usp_Auth_Complete`, `usp_Auth_Logout`, `usp_Session_Get`, `usp_Users_CreateFirstAdmin`,
`usp_Users_Create`, `usp_Users_SetOwnPassword`, și la final rolul `licenta_app`.

În `002_users_admin.sql`: constrângerea de evenimente din jurnal lărgită, tabelul
`UserPreferences`, ajutătorul `internal.usp_Session_RequireAdmin`, apoi procedurile din `app`:
`usp_Users_List`, `usp_Users_SetActive`, `usp_Users_ResetPassword`, `usp_Users_Unlock`,
`usp_Preferences_Get`, `usp_Preferences_Set`. **La final, 002 recreează cu `ALTER PROCEDURE`
toate procedurile din 001** (protecția împotriva apelului într-o tranzacție), deci textul
curent al oricărei proceduri din `app` se citește din 002, nu din 001.

În `003_projects_dataset.sql`: funcția `internal.ufn_IsValidText` (regula de text folosită de
constrângeri și de proceduri), tabelele `Projects`, `DefectTypes`, `Images`, `Annotations`,
vederea indexată `ImageGroupSplits` (un grup de aproape-duplicate are o singură parte), apoi
procedurile din `app`: `usp_Projects_List / _Create / _Update / _SetArchived / _SetRoi`,
`usp_DefectTypes_List / _Add / _Update`, `usp_Images_List / _Add / _SetLabel / _Delete`,
`usp_Annotations_Save / _Delete`. Toate cer o sesiune de Admin. **Textul curent al
`usp_Projects_SetRoi` este în `007_inspections.sql`** (refuză și când proiectul are un model).
**Textul curent al `usp_Inspection_Projects_List` este în `008_inspection_auto_record.sql`.**

În `004_dataset_evaluation.sql`: coloanele `MinOkImages`, `MinImagesPerDefectType`,
`TargetAccuracyPermille` în `Projects`, tabelul `DatasetEvaluations`, funcția
`internal.ufn_DatasetStamp` (SHA-256 peste tot ce poate schimba rezultatul unei evaluări),
apoi procedurile din `app`: `usp_Projects_List` (recreată, cu pragurile),
`usp_Projects_SetThresholds`, `usp_DatasetEvaluations_GetStamp / _Save / _List / _Get`.
Textul curent al lui `usp_Projects_List` se citește din 004, nu din 003.

În `005_training.sql`: tabelele `TrainingRuns` (cele mai noi 50 pe proiect) și `Models` (un
Champion, un Challenger și cel mult 3 arhivate pe proiect), apoi procedurile din `app`:
`usp_TrainingRuns_Start` (verifică în bază poarta antrenării: evaluare curentă, verdict diferit
de roșu), `usp_TrainingRuns_Complete` (înregistrează modelul; primul devine Champion),
`usp_TrainingRuns_Finish` (eșec sau anulare), `usp_TrainingRuns_List`, `usp_Models_List / _Get /
_SetChampion`. Toate cer o sesiune de Admin.

O migrare aplicată pe un calculator real nu se mai modifică: schimbările vin într-un fișier
nou, `013_….sql`, iar `SchemaInfo.ExpectedVersion` din `Licenta.Core` crește odată cu el.

## Serverul ML (`ml/`)

Contractul este `docs/api.md`; orice schimbare de endpoint, cod de eroare sau variabilă de
mediu se face întâi acolo, apoi în Python și în `Licenta.Core/Ml/`.

| Fișier | Rol |
|---|---|
| `pyproject.toml` | Pachetul `licenta-ml`: dependențele directe (versiuni exacte), configurarea pytest |
| `requirements.lock` | Toate dependențele serverului și ale testelor, cu hash-uri (generat cu `pip-compile`) |
| `requirements-pip.lock` | `pip` însuși, cu hash-uri; se instalează primul |
| `requirements-torch.lock` | PyTorch cu CUDA pentru Windows și dependențele lui, cu hash-uri |
| `setup.ps1` | Creează `ml\.venv`, instalează totul și descarcă toate fișierele de ponderi preantrenate în `ml\weights`; `-SkipTorch`, `-SkipWeights`, `-Recreate` |
| `README.md` | Instalare, rularea testelor, cum este pornit serverul |
| `licenta_ml/server/main.py` | Punctul de intrare (`python -m licenta_ml.server`): setări, socketul pe `127.0.0.1`, linia `LICENTA_ML_READY`, uvicorn, coduri de ieșire |
| `licenta_ml/server/config.py` | Citește și validează variabilele de mediu; scoate token-ul din mediu |
| `licenta_ml/server/security.py` | Filtrul aplicat fiecărei cereri: token (timp constant), antetul `Host`, limita de corp |
| `licenta_ml/server/protocol.py` | Limita de timp pentru antetul unei cereri: conexiunile care nu trimit nimic sunt închise |
| `licenta_ml/server/app.py` | `create_app`: rutele și transformarea oricărei erori în corpul uniform |
| `licenta_ml/server/errors.py` | Tabelul codurilor de eroare (cod → stare HTTP și mesaj generic); `JOB_ERRORS`: codurile cu care poate eșua un job (apar doar în obiectul `Job`) |
| `licenta_ml/server/schemas.py` | Modelele pydantic ale cererilor și răspunsurilor |
| `licenta_ml/server/gpu.py` | `/gpu`: citirea plăcii prin NVML, fără PyTorch |
| `licenta_ml/server/jobs.py` | `JobManager`: un singur job activ, progres, anulare, ultimele 20 păstrate; `JobFailedError` (un job care eșuează cu un cod anume) |
| `licenta_ml/server/job_kinds.py` | Tipurile de joburi înregistrate: `environment_check`, `dataset_evaluation`, `training` |
| `licenta_ml/server/lifecycle.py` | Oprirea ordonată (`/shutdown`, semnale) și urmărirea intrării standard (aplicația a dispărut); pe Windows pipe-ul este interogat periodic, nu citit blocant |
| `licenta_ml/server/paths.py` | `resolve_in_root`: validarea căilor relative la rădăcina de date |
| `licenta_ml/dataset_quality/params.py` | Parametrii jobului `dataset_evaluation`: toate regulile de validare din `docs/api.md` |
| `licenta_ml/dataset_quality/imaging.py` | Citirea sigură a copiilor de lucru și a măștilor (cale rezolvată din nou, limită de mărime, doar PNG de 512×512) |
| `licenta_ml/dataset_quality/scan.py` | Citește fiecare imagine o dată și păstrează doar statistici: claritate, luminozitate, amprentă, miniatură, histograma măștii |
| `licenta_ml/dataset_quality/quantity.py`, `quality.py` | Verificările de cantitate și de calitate (funcții pure peste statistici) și **pragurile lor**; căutarea de aproape-duplicate |
| `licenta_ml/dataset_quality/features.py` | Trăsăturile din backbone: vector global și petice pentru estimare |
| `licenta_ml/dataset_quality/diversity.py` | Verificările de diversitate și pragurile lor (calibrate doar pe imagini sintetice) |
| `licenta_ml/dataset_quality/estimate.py` | Curba de învățare cu PatchCore redus: validare încrucișată doar pe partea de antrenare, AUROC, extrapolare |
| `licenta_ml/dataset_quality/deep.py` | Punctul unic de intrare pentru verificările care au nevoie de PyTorch; decide ce grupă este sărită și de ce |
| `licenta_ml/dataset_quality/scoring.py` | Scorul, verdictul, ordinea constatărilor și forma raportului |
| `licenta_ml/dataset_quality/evaluate.py` | Jobul cap-coadă: citire, verificări, partea cu PyTorch, raport |
| `licenta_ml/dataset_quality/types.py` | Tipurile comune (`ImageEntry`, `ImageStats`, `Finding`, `GroupResult`) |
| `licenta_ml/models/backbone.py` | WideResNet50-2: numele, adresa, mărimea și SHA-256 ale fișierului de ponderi; verificare și încărcare doar prin `safetensors` |
| `licenta_ml/models/wide_resnet.py` | Definiția rețelei (până la `layer3`), cu aceleași nume de parametri ca fișierul de ponderi |
| `licenta_ml/models/pretrained.py` | Registrul fișierelor de ponderi preantrenate (WideResNet50-2, ResNet-34, MiT-B0): nume, adresă cu revizie fixată, mărime, SHA-256, licență; verificare și încărcare doar prin `safetensors` |
| `licenta_ml/models/patchcore.py` | PatchCore (implementare proprie): trăsături din `layer2` + `layer3`, bancă de memorie redusă prin coreset, scor pe imagine și hartă de anomalie |
| `licenta_ml/models/mit.py`, `segformer.py` | Encoderul MiT-B0 și SegFormer (definiție proprie, aceleași nume de parametri ca fișierul de ponderi) |
| `licenta_ml/models/resnet.py`, `unetpp.py` | Encoderul ResNet-34 și U-Net++ (definiție proprie) |
| `licenta_ml/models/segmentation.py` | Punctul comun al celor două rețele de segmentare: construire după nume, descrierea arhitecturii (scrisă în `meta.json`), normalizarea intrării |
| `licenta_ml/training/params.py` | Parametrii jobului `training`: toate regulile de validare din `docs/api.md` (inclusiv „un grup nu poate fi și în antrenare, și în test”) |
| `licenta_ml/training/data.py` | `ImageStore` (citirea imaginilor și a măștilor, memoria tampon limitată), `DataAudit` (cine a citit ce și în ce scop: baza testelor „nicio poză de test nu ajunge la antrenare”), augmentarea |
| `licenta_ml/training/folds.py` | Părțile validării încrucișate, pe grupuri și stratificate; bucata de validare internă pentru oprirea timpurie |
| `licenta_ml/training/segtrain.py` | **Rețeta de antrenare a segmentării** (`SegmentationRecipe`): optimizator, rată de învățare, pierdere, oprire timpurie, precizie mixtă; predicția și trăsăturile pentru meta-model |
| `licenta_ml/training/meta.py` | Meta-modelul: standardizare, regresie logistică (NumPy), forma lui în JSON |
| `licenta_ml/training/metrics.py` | AUROC, Clopper–Pearson, alegerea pragului, compromisul pragului pe mai multe rate de ratări (`threshold_tradeoff`), alegerea rețelelor care dau harta fiecărui tip de defect (`choose_fusion_networks`, `SINGLE_NETWORK_MARGIN`), matricea de confuzie, numerele pe tip de defect |
| `licenta_ml/training/artifacts.py` | Scrierea fișierelor unui model (nume temporar, hash, redenumire), `meta.json`, `load_bundle` (verifică SHA-256 înainte de a citi) și `Bundle.predict` (folosite și de inspecție); `SegmentationFusion`: singura implementare a hărții comune a celor două rețele (`class_networks` cu `fusion_networks` din `meta.json`; `mean_probability` pentru modelele de dinainte de 0.9.0) |
| `licenta_ml/training/pipeline.py` | **Jobul `training` cap-coadă**: etapele, progresul, anularea, codurile de eșec, eliberarea memoriei plăcii, ștergerea folderului neterminat |
| `licenta_ml/inference/engine.py` | **Sesiunea de inspecție** (`InferenceEngine`): cel mult una, modelul Champion încărcat o dată și încălzit, limita de încărcare (150 s), excluderea reciprocă cu joburile (`JobManager.reserve_exclusive`), predicția și forma răspunsului, eliberarea memoriei plăcii |
| `licenta_ml/inference/images.py` | Citirea unei copii de lucru din folderul de date și decodarea unui PNG primit în cerere (512×512, 8 biți, verificat din antet înainte de decodare) |
| `licenta_ml/retraining/params.py`, `licenta_ml/retraining/evaluate.py` | Jobul `model_evaluation`: măsoară din nou un model stocat (Champion-ul) pe pozele de test primite, cu `measure_test` din `training/pipeline.py` (același cod ca etapa de test a antrenării); `model_unavailable` când clasele active trimise nu sunt cele ale modelului |
| `licenta_ml/tools/fetch_weights.py` | Descarcă ponderile din registru (rulat doar de `setup.ps1`, niciodată de server) |
| `licenta_ml/tools/validate_patchcore.py` | Validarea PatchCore pe MVTec AD (setul se descarcă separat, în afara repo-ului). Din `ml`: `python -I -m licenta_ml.tools.validate_patchcore <folder MVTec> <categorie>`; opțiunile sunt în capul fișierului |
| `weights/` | Fișierele de ponderi descărcate (ignorat de git) |
| `tests/` | Teste pytest: securitate, `/health` și `/gpu`, joburi, căi, setări, procesul real pornit ca de aplicație, „fără import de torch”; `test_dq_*` (parametri, citire, cantitate, calitate, scor, job), `test_backbone`, `test_features`, `test_diversity`, `test_estimate`, `test_deep`, `test_fetch_weights`; pentru antrenare: `test_patchcore`, `test_pretrained`, `test_segformer`, `test_unetpp`, `test_segmentation`, `test_training_*` (parametri, părți, meta-model, metrici, modele, job cu modele false și reale, API), cu generatoarele `training_synthetic.py` și `patchcore_synthetic.py`; pentru inspecție: `test_inference_api` (sesiunea și endpoint-urile, cu modele false) și `test_inference_real` (aceeași ieșire ca la antrenare, cu modelele reale) |

## Servicii și view-model-uri (`Licenta.Core/`)

| Fișier | Rol |
|---|---|
| `Auth/IAuthService.cs`, `Auth/AuthService.cs` | Login, logout, primul Admin, creare cont, schimbarea parolei, re-hash, verificarea sesiunii (`CheckSessionAsync`) |
| `Auth/ISessionContext.cs`, `Auth/SessionContext.cs` | Utilizatorul curent și token-ul de sesiune (doar în memorie) |
| `Auth/AuthResults.cs` | Stările întoarse către interfață (`LoginStatus`, `CreateUserStatus`, `ChangePasswordStatus`, `SessionCheck`) |
| `Auth/Role.cs`, `Auth/RoleNames.cs` | Rolurile și numele lor din baza de date |
| `Auth/UsernameRules.cs`, `Auth/PasswordRules.cs` | Regulile de nume și parolă aplicate pe client (parola: oricare nevidă, cel mult 128) |
| `Auth/RememberedLoginService.cs` | **Login păstrat pe calculator** (`IRememberedLoginService`): `RememberAsync` (după login, deblocare, schimbarea parolei), `ResumeAsync` (la pornire și când sesiunea expiră), `ForgetAsync` (Sign out); token-ul în `station/remembered-login.bin`, criptat prin `ISecretProtector`; apelurile spre bază în `Data/SqlAuthRepository.Remember.cs` (`IRememberedLoginRepository`) |
| `Storage/LastProjectStore.cs` | Ultimul proiect al fiecărui utilizator pe calculator (`station/last-project-{UserId}.txt`), folosit de `ProjectSelection` |
| `Auth/AuthenticatedUser.cs` | Utilizatorul autentificat |
| `Users/IUserAdminService.cs`, `Users/UserAdminService.cs` | Operațiile paginii Users: listă, activare / dezactivare, resetare parolă, deblocare |
| `Ui/IUserPreferencesService.cs`, `Ui/UserPreferencesService.cs` | Limba și tema utilizatorului, păstrate în baza de date |
| `Ui/UserPreferences.cs`, `Ui/PreferenceNames.cs` | `AppLanguage`, `AppTheme` și valorile lor din bază și din configurare |
| `Ui/NavigationPolicy.cs` | **Singurul loc** care spune ce rol vede ce pagină; enum-ul `AppPage` |
| `Ui/UiOptions.cs` | Secțiunea `Ui` din configurare (limbă, temă, minute până la blocare, `AllowMultipleInstances`) și validarea ei |
| `Ui/SingleInstance.cs` | O singură copie a aplicației pe calculator (obiect de sistem cu nume) |
| `Ui/InactivityMonitor.cs` | Timpul de la ultima acțiune a utilizatorului |
| `Ui/TextKeys.cs` | Cheile de text folosite din C# |
| `Ui/UiAbstractions.cs` | Ce cer view-model-urile de la interfață: `ILocalizer`, `IAppearanceService`, `IAppNavigator`, `IDialogService`, `ISessionGuard` (verificarea sesiunii la cerere, `KeepSessionAlive` pentru o lucrare lungă și `RenewSessionAsync`, care așteaptă o autentificare nouă), `ISystemAwake` (calculatorul nu intră singur în repaus), `IUserActivity` (`HoldActive`: fereastra nu se blochează singură cât cineva îl ține), `ISaveFilePicker` (numele fișierului de export), `ViewScope` |
| `ViewModels/LoginViewModel.cs`, `ViewModels/FirstAdminViewModel.cs` | Ecranele de login și de prim administrator |
| `ViewModels/StartupSignIn.cs` | La pornire: sesiune din login-ul păstrat, apoi limba și tema utilizatorului (`App.xaml.cs` deschide atunci direct fereastra principală) |
| `ViewModels/ShellViewModel.cs` | Fereastra principală: paginile permise, blocarea, verificarea periodică a sesiunii (și sub blocare, cât o antrenare a cerut `KeepSessionAlive`), deconectarea (`SignOutAsync`, apelată din Settings; uită și login-ul păstrat); o sesiune încheiată este întâi înlocuită din login-ul păstrat (`TryResumeAsync`), apoi, cât cineva ține `KeepSessionAlive`, blochează fereastra în loc să o părăsească (`AskSessionAsync`, `RenewSessionAsync`); implementează `IShellCommands` (`OpenPage`, `SignOutAsync`) pentru pagini |
| `ViewModels/UsersViewModel.cs` | Pagina Users |
| `ViewModels/SettingsViewModel.cs` | Pagina Settings: limbă, temă, schimbarea parolei proprii, cardul Account cu **Sign out**, cardul ML environment (doar Admin, `MlEnvironment`) |
| `ViewModels/CamerasViewModel.cs` | Pagina **Cameras** (doar Admin). Fila Network: lista camerelor de rețea, editorul (nume, adresă, utilizator, „Remove the saved password”), `AddCameraCommand`, `SaveCameraAsync`, `TestCameraCommand` (doar pentru ce e salvat; `TestHint` spune de ce nu), `RemoveCameraCommand` (cu confirmare), `CancelEditCommand`. Fila Local: camerele Windows, `RefreshLocalCommand`, `TestLocalCommand`; testul așteaptă primul cadru cel mult `TestTimeout` |
| `ViewModels/CameraChoiceViewModel.cs` | Alegerea camerei din paginile Dataset și Inspection: felul („Local” / „Network”), apoi camera din `Options` (`CameraOption`, după nume; `SelectedOption` ținut pe fel), `ToSource()`, camera nou adăugată devine implicită, numele camerelor locale (`BuildLocal`), mesajele pentru o cameră nedeschisă sau pierdută, avertismentul de reconectare (`Watch` / `Unwatch`, `IsReconnecting`) |
| `ViewModels/DashboardViewModel.cs` | Pagina de start (Home, `AppPage.Dashboard`): proiectele utilizatorului (`IInspectionService.ListProjectsAsync`), „Inspect” și, pentru Admin, „Training”, care aleg proiectul și deschid pagina |
| `ViewModels/MlEnvironmentViewModel.cs` | Cardul ML environment din Settings: starea serverului ML și verificarea mediului ML (placa grafică prin NVML, PyTorch prin jobul `environment_check`) |
| `ViewModels/ProjectsViewModel.cs` | Pagina Projects (proiecte, ROI, tipuri de defecte); `DatasetPageViewModel` (baza comună a paginilor Projects, Dataset și Training: `RunAsync` cu steagul „ocupat”, `WhenIdleAsync`) și `ProjectSelection` (proiectul curent al ferestrei, păstrat pe calculator prin `ILastProjectStore`; `GetProjectIdAsync` la deschiderea paginilor Dataset, Training și Inspection) |
| `ViewModels/DatasetViewModel.cs` | Pagina Dataset: alegerea proiectului, import, filtrul listei, editorul Brush (masca, tipul de defect, salvare), eticheta, ștergerea, camera |
| `ViewModels/DatasetViewModel.Evaluation.cs` | Fila Evaluation a paginii Dataset: pornire, progres, anulare, raport, istoric, starea „poate fi antrenat”, filtrarea listei după pozele unei constatări |
| `ViewModels/EvaluationTexts.cs` | Compune textul fiecărei constatări (titlu și recomandare) din cod și numere; **un cod nou de constatare se adaugă aici** |
| `ViewModels/TrainingViewModel.cs` | Pagina Training: alegerea proiectului, poarta antrenării, pornire, progres pe etape, anulare, lista de modele și raportul celui ales, „Make champion”, istoricul antrenărilor; pornește serverul ML din timp (`Prestart`); ține sesiunea și calculatorul treaz cât rulează antrenarea și dă serviciului `RenewSessionFromAnyThreadAsync` |
| `ViewModels/TrainingTexts.cs` | Cheile de text și formatele de numere ale paginii Training (etape, stări, mesaje de eșec, procente rotunjite în direcția sigură) |
| `ViewModels/InspectionViewModel.cs` | Pagina Inspection: proiectul, sursa (fișier, folder, cameră), pornire și oprire, rezultatul curent, lista rezultatelor (pozele doar pentru cele mai noi), „Record” la cameră, cadrele inutilizabile sărite; ține fereastra neblocată și sistemul treaz cât rulează; fără Champion, camera doar se previzualizează (`RunPreviewAsync`, `IsPreviewOnly`) |
| `ViewModels/InspectionViewModel.Feedback.cs` | Cardul de feedback din pagina Inspection: OK / NOK pe rezultatul înregistrat ales, Brush-ul rapid (pornește de la harta prezisă), mesajele pentru fiecare rezultat, cererea de verificare a cozii după un feedback care atinge pragul; **„Undo”** (`FeedbackUndoCommand`: întrebare de confirmare, apoi `IFeedbackService.UndoAsync` cu `FeedbackId` ținut de rând) |
| `ViewModels/TrainingViewModel.Retraining.cs` | Cardul de re-antrenare din pagina Training: coada și pragul proiectului, „Retrain now”, lista re-antrenărilor, **pornirea automată** (`IRetrainingTrigger.CheckAsync`: doar Admin, fereastră deblocată, nimic altceva în lucru; un proiect refuzat nu este reîncercat până nu i se schimbă coada) |
| `ViewModels/HistoryViewModel.cs` | Pagina History: filtre, pagini, detaliul unei inspecții (poza și harta citite de pe disc), exportul CSV cu progres și anulare |
| `ViewModels/Common.cs` | `PageViewModel` (baza paginilor), `Choice<T>`, mesajul comun de „prea multe încercări” |
| `Data/IAuthRepository.cs`, `Data/SqlAuthRepository.cs` | Apelurile către procedurile din migrarea 001; singurul loc cu `SqlClient` |
| `Data/IUserAdminRepository.cs`, `Data/SqlAuthRepository.Admin.cs` | Apelurile către procedurile din migrarea 002 |
| `Data/IDatasetRepository.cs`, `Data/SqlAuthRepository.Dataset.cs` | Apelurile către procedurile din migrarea 003; `DatasetDbStatus` |
| `Data/IEvaluationRepository.cs`, `Data/SqlAuthRepository.Evaluation.cs` | Apelurile către procedurile din migrarea 004 |
| `Data/ITrainingRepository.cs`, `Data/SqlAuthRepository.Training.cs` | Apelurile către procedurile din migrările 005, 006 și 010 (inclusiv `HeartbeatTrainingRunAsync`, singurul apel fără sesiune în afara autentificării); fiecare rând primit este verificat din nou |
| `Data/IInspectionRepository.cs`, `Data/SqlAuthRepository.Inspection.cs` | Apelurile către procedurile din migrarea 007; `InspectionDbStatus`, `InspectionDbRules` (aceleași limite ca în SQL) |
| `Data/IFeedbackRepository.cs`, `Data/SqlAuthRepository.Feedback.cs` | Apelurile către procedurile din migrările 009 și 011 (`UndoFeedbackAsync`, cu `CheckUndoneFeedback` pentru rândul primit; `CheckExistingFeedback` pentru răspunsul 3 al lui `usp_Feedback_Add`); `FeedbackDbStatus`, `FeedbackDbOutcome`, `FeedbackDbRules` (limitele și codurile motivelor, aceleași ca în SQL) |
| `Data/SqlConnectionFactory.cs` | Creează conexiunile |
| `Data/DatabaseOptions.cs`, `Data/DatabaseOptionsValidator.cs` | Connection string-ul și regulile lui (criptare, certificat) |
| `Data/DataAccessException.cs` | Eroarea de acces la date care ajunge la interfață |
| `Security/IPasswordHasher.cs`, `Security/BCryptPasswordHasher.cs` | BCrypt pe fir de fundal |
| `Security/BcryptCost.cs` | Costul BCrypt acceptat (10–16) |
| `App/IAppStateService.cs`, `App/AppStateService.cs` | Starea bazei la pornire; `SchemaInfo.ExpectedVersion` |
| `Ml/IMlServerHost.cs` | Contractele serverului ML în C#: stările (`MlServerState`), „motivul” (`IMlServerLease`), `IMlServerHost`, și ce pornește efectiv un proces (`IMlServerLauncher`, `IMlServerProcess`) |
| `Ml/MlServerHost.cs` | **Ciclul de viață al serverului ML**: pornire la cerere, numărarea motivelor, temporizatorul de inactivitate, repornirea la cădere și limita ei, oprirea la ieșire |
| `Ml/ProcessMlServerLauncher.cs` | Pornește procesul Python: token nou, variabile de mediu, citirea portului de pe ieșirea standard, primul `/health`, oprirea arborelui de procese; `BoundedLineReader` |
| `Ml/WindowsJobObject.cs` | Job Object-ul care oprește serverul odată cu aplicația, oricum s-ar închide ea |
| `Ml/MlHttpChannel.cs` | Singurul loc care trimite HTTP către server: antetul cu token, limite de timp și de mărime, erorile → `MlServerException` |
| `Ml/MlClient.cs` | `IMlClient`: câte o metodă per endpoint; `RunJobAsync` pornește un job și îl urmărește până la capăt; inspecția: `OpenInferenceAsync`, `PredictImageAsync`, `PredictPathAsync`, `CloseInferenceAsync` (răspunsul și harta primită sunt verificate aici) |
| `Ml/MlContracts.cs` | Tipurile din `docs/api.md` (`MlHealth`, `MlGpuInfo`, `MlJob`, `MlEnvironmentReport`, `MlInferenceSession`, `MlPrediction`) și serializarea lor JSON; `MlApi`: numele joburilor, ale etapelor și ale codurilor de eșec |
| `Ml/MlServerException.cs` | `MlErrorKind` și excepția care ajunge la view-model-uri |
| `Ml/MlOptions.cs` | Secțiunea `Ml` din configurare (minute până la oprire, folderul serverului, timp maxim de pornire) și validarea ei |
| `Storage/StorageOptions.cs` | Secțiunea `Storage` din configurare: rădăcina de date (implicit `%LOCALAPPDATA%\Licenta\data`) și validarea ei |
| `Storage/DataRootGuard.cs` | Creează rădăcina de date cu drepturi explicite și refuză una pe care alt cont Windows o deține sau o poate modifica; rulat la pornire |
| `Storage/SafeFile.cs` | Acces la fișiere sub rădăcina de date fără a urma legături: forma căii relative, verificarea fiecărui folder, verificarea căii reale a fișierului deschis |
| `Storage/ProjectStore.cs` | `ProjectPaths` (unde stau originalul, copia de lucru, masca, folderul unui model și fișierele unei inspecții) și `IProjectStore` (citire, scriere atomică, ștergere, SHA-256 al unui fișier, ștergerea folderului unui model, `ListModelFolders`) |
| `Dataset/DatasetModels.cs` | Tipurile datasetului (`ProjectInfo`, `DefectType`, `DatasetImage`, `RegionOfInterest`, `QualityThresholds`, enum-urile) și `DatasetRules`: toate limitele și regulile de validare, aceleași ca în bază |
| `Evaluation/EvaluationModels.cs` | Raportul unei evaluări (`EvaluationReport`, `EvaluationFinding`…), limitele lui, `TrainingGate` / `TrainingReadiness` (poarta antrenării), `IDatasetEvaluationService` |
| `Evaluation/EvaluationReportJson.cs` | Citirea strictă și scrierea raportului (aceeași formă de la serverul ML și din bază) |
| `Evaluation/DatasetEvaluationService.cs` | **Evaluarea cap-coadă**: ștampilă, citirea datasetului, parametrii jobului (`BuildParameters`), job, validare, salvare; istoric; praguri |
| `Training/TrainingModels.cs` | Tipurile antrenării (`TrainingSettings`, `TrainingStage`, `TrainingStatus`, `TestMetrics`, rezumatele de model și de rulare), `TrainingRules` (**constantele trimise serverului: 5 părți, 60 de epoci, limitele**), `TrainingErrorCodes`, `ITrainingService` |
| `Training/TrainingMetrics.cs` | Recalcularea metricilor din matricea de confuzie, intervalul Clopper–Pearson, „ținta este susținută de limita de jos” (`TargetSupported`) |
| `Training/TrainingReportJson.cs` | Citirea strictă a rezultatului jobului `training` și forma păstrată în bază |
| `Training/TrainingService.cs` | **Antrenarea cap-coadă în aplicație**: poarta, citirea datasetului, rândul din bază, jobul, validarea raportului, hash-ul fișierelor, înregistrarea modelului, curățenia la eșec și a folderelor de model rămase fără rând în bază (`SweepModelFoldersAsync`); listele de modele și de rulări; `SetChampionAsync`; lease-ul rulării (`RunLease`: reînnoire la 15 s, oprirea jobului când lease-ul este pierdut) și repetarea înregistrării după o autentificare nouă (`CloseCallAsync`) |
| `Dataset/DatasetSnapshotReader.cs` | Citește datasetul între două ștampile egale (folosit de evaluare și de antrenare) |
| `Dataset/IDatasetServices.cs` | `IProjectService`, `IDatasetService`, `ICameraService` (`OpenAsync(CameraSource)`, `ListNetworkCamerasAsync`, `ListLocalCamerasAsync`) / `ICameraSession` (`Lost`, `IsReconnecting`, `ReconnectingChanged`), `DatasetStatus` și tipurile de rezultat |
| `Camera/CameraSource.cs` | `CameraSource` (`Local(index 0–9)` sau `Network(id)`), `LocalCameraInfo` (index + numele din Windows), `CameraOpenStatus`, `CameraOpenResult` |
| `Camera/NetworkCameraAddress.cs` | **Validarea adresei** camerei de rețea (doar `rtsp://` / `rtsps://`, fără utilizator și parolă în ea), forma canonică, regulile pentru utilizator și parolă, adresa de conectare (`ToConnectionAddress`), `HasSameEndpoint` |
| `Camera/NetworkCameraStore.cs` | `INetworkCameraStore` și `NetworkCameraStore`: cel mult 16 camere ale stației în `station/network-camera.bin` (JSON `v2` criptat prin `ISecretProtector`; citește și fișierul `v1` al Pasului 9; scriere în doi pași prin `network-camera.next.bin`), doar Admin scrie, regula de păstrare a parolei (doar pentru aceeași cameră); `NetworkCameraNames` (regulile numelui), `NetworkCameraInfo` (fără parolă, pentru pagini), `NetworkCameraSettings` (cu parolă, doar pentru deschidere), `NetworkCameraSaveResult` |
| `Security/ISecretProtector.cs` | Criptarea unui secret pentru contul curent; implementarea reală este `Licenta/Services/DpapiSecretProtector.cs` |
| `Dataset/ProjectService.cs` | Proiecte și tipuri de defecte: validare locală, apelul către bază, maparea stărilor |
| `Dataset/DatasetService.cs` | **Importul** (fișiere, folder, cadru de cameră), eticheta, ștergerea, citirea copiei de lucru, încărcarea și salvarea măștii; ordinea „fișier înaintea rândului, rând înaintea ștergerii” |
| `Dataset/ImageProcessor.cs` | Decodarea unui fișier importat (format din conținut, limite verificate din antet), copia de lucru 512×512 (orientare EXIF, ROI, completare cu negru), `Layout` (unde stă poza în copia de lucru), `PerceptualHash` (dHash), `CameraFrame` |
| `Inspection/InspectionModels.cs` | Tipurile inspecției (`InspectionProject`, `InspectionResult`, `InspectionStatus`, filtrul istoricului), `InspectionRules` (limite: fișiere păstrate, cadre inutilizabile la rând), interfețele `IInspectionService` și `IInspectionSession` |
| `Inspection/InspectionService.cs` | **Inspecția cap-coadă**: deschiderea sesiunii pe server cu modelul Champion, copia de lucru, predicția, verificarea răspunsului, scrierea fișierelor înaintea rândului din bază, ștergerea fișierelor inspecțiilor scoase de bază, redeschiderea când Champion-ul s-a schimbat sau serverul a repornit; istoricul și exportul CSV |
| `Inspection/InspectionCsv.cs` | Forma fișierului CSV (coloane, separatori, protecția împotriva formulelor) |
| `Inspection/StoredPng.cs` | Verificarea ieftină a unei poze păstrate (semnătură PNG, 512×512, 8 biți, mărime) înainte de orice decodare |
| `Inspection/InspectionActivity.cs` | Dacă aplicația are o sesiune de inspecție deschisă; o antrenare întreabă înainte de a scrie ceva |
| `Feedback/FeedbackModels.cs`, `Feedback/FeedbackService.cs` | **Feedback-ul unei inspecții** (`IFeedbackService.SubmitAsync`): verifică poza păstrată, calculează hash-ul și amprenta, verifică și recodează masca (pixelii unui tip dezactivat sunt șterși), scrie fișierele înaintea rândului și le șterge când poza nu a intrat în dataset; **retragerea** (`UndoAsync`): întâi rândul din bază, apoi fișierele, cu cheile întoarse de bază |
| `Retraining/RetrainingModels.cs` | Tipurile re-antrenării (`RetrainingStatus`, `RetrainingResult`, `RetrainingSummary`, `RetrainingRules`), interfețele `IRetrainingService` și `IRetrainingTrigger` |
| `Retraining/RetrainingService.cs` | **Re-antrenarea cap-coadă** (`RunAsync`): `_Begin`, evaluarea datasetului dacă nu e la zi, antrenarea Challenger-ului (`ITrainingService`), măsurarea Champion-ului pe setul de test curent (jobul `model_evaluation`, clasele din raportul lui stocat, fișierele verificate cu hash), `_Complete` (decizia o ia baza); orice ieșire după `_Begin` închide re-antrenarea |
| `Retraining/ModelEvaluationJson.cs` | Parametrii jobului `model_evaluation` și citirea strictă a rezultatului lui (numărul de poze, id-urile, clasele, matricea) |
| `Dataset/SplitPlanner.cs` | **Setul fix de test**: decide o singură dată partea unei imagini noi (grupuri de aproape-duplicate, proporție pe etichetă) |
| `Dataset/MaskDocument.cs` | Masca din editorul Brush (desen, radieră, anulare / refacere, „modificat față de ce e salvat”), `MaskCodec` (PNG cu un canal), `OriginalNames` (curățarea numelui de fișier) |
| `Logging/CoreLog.cs` | Toate mesajele de log din Core |
| `Logging/CoreLog.Camera.cs` | Mesajele de log ale camerei de rețea (8100–8104); niciunul nu conține numele, adresa, utilizatorul sau parola |
| `ServiceCollectionExtensions.cs` | `AddLicentaCore` (servicii), `AddLicentaMl` (serverul ML, singleton), `AddLicentaDataset` (proiecte, dataset, fișiere, evaluarea datasetului, antrenarea), `AddLicentaStation` (camerele de rețea ale stației; cere un `ISecretProtector` înregistrat de aplicație) și `AddLicentaViewModels` (view-model-uri, câte un set per fereastră) |

## Aplicația WPF (`Licenta/`)

Ferestrele și paginile conțin doar ce nu poate face un view-model fără WPF: mută parola din
câmp în view-model, golesc câmpul, mută focusul. Restul este legat prin binding.

| Fișier | Rol |
|---|---|
| `App.xaml`, `App.xaml.cs` | Stilurile WPF-UI și stilurile comune ale paginilor (titluri, etichete, **rândurile unei liste**: `ListTitleText`, `ListSecondaryText` — al doilea rămâne lizibil pe rândul selectat, în ambele teme); pornire: log, configurare, host și servicii, tratarea globală a excepțiilor, alegerea primei ferestre |
| `Services/WindowNavigator.cs` | Trecerea de la o fereastră la alta, câte un set de servicii per fereastră; închiderea aplicației. Fereastra veche se închide abia după ce cea nouă s-a desenat (altfel fereastra nouă rămânea uneori goală) |
| `Services/AppearanceService.cs` | Aplică limba și tema în toată aplicația |
| `Services/Localizer.cs` | Textele pentru view-model-uri (`ILocalizer`) |
| `Services/DialogService.cs` | Dialogurile de confirmare din fereastra principală |
| `Services/MlServerShutdown.cs` | Oprește serverul ML când se oprește hostul aplicației |
| `Services/SystemAwake.cs` | `ISystemAwake`: cere Windows-ului să nu intre singur în repaus cât rulează o antrenare (`PowerCreateRequest` / `PowerSetRequest`) |
| `Services/FilePicker.cs` | Dialogurile Windows pentru alegerea fișierelor și a folderului de importat sau de inspectat și pentru numele fișierului de export |
| `Services/LocalCameraList.cs` | Camerele locale cu numele din Windows (enumerarea DirectShow prin COM, pe un fir de fundal; ordinea este indexul OpenCV); eșecul înseamnă `null` și o linie în log (8110) |
| `Services/OpenCvCameraService.cs` | Camera (OpenCvSharp4): listele de camere (de rețea din depozit, locale prin `LocalCameraList`); locală prin DirectShow, de rețea prin FFmpeg (RTSP peste TCP, limite de timp `NetworkOpenTimeout` / `NetworkReadTimeout`); citire pe fir de fundal, doar ultimul cadru, cadre validate ca mărime; reconectarea (`MaxReconnects`, `ReconnectPause`), `Lost`, `IsReconnecting` |
| `Services/DpapiSecretProtector.cs` | `ISecretProtector` cu DPAPI, pentru contul Windows curent |
| `Views/LoginWindow.xaml` | Login |
| `Views/FirstAdminWindow.xaml` | Crearea primului administrator |
| `Views/ShellWindow.xaml`, `.xaml.cs` | Fereastra principală: bara de titlu cu utilizatorul, meniul lateral, ecranul de blocare; legătura dintre pagini și `AppPage` (`PageMap`) |
| `Views/DashboardPage.xaml` | Pagina de start (Home): cardurile proiectelor cu butoanele Inspect / Training |
| `Views/SettingsPage.xaml` | Pagina Settings: limbă și temă, parola, cardul ML environment (Admin), cardul Account cu Sign out |
| `Views/ProjectsPage.xaml` | Pagina Projects: lista, formularul de proiect (cu ROI și cerințele pentru dataset), tipurile de defecte |
| `Views/DatasetPage.xaml`, `.xaml.cs` | Pagina Dataset: bara de import, lista de imagini, filele „Mark defects” (editorul) și „Evaluation” (raportul), panoul camerei; codul arată doar previzualizarea camerei |
| `Views/MaskCanvas.cs` | Suprafața de desen a uneltei Brush (zoom, mutare, pensulă), `DefectPalette` (culorile tipurilor de defecte), `ThumbnailImage` (miniaturile din listă) |
| `Views/TrainingPage.xaml` | Pagina Training: setările și poarta, progresul, lista de modele cu raportul celui ales, istoricul antrenărilor |
| `Views/InspectionPage.xaml`, `.xaml.cs` | Pagina Inspection: sursa, verdictul, scorurile, timpul, lista rezultatelor; codul arată doar previzualizarea camerei (`CameraPreview`, când proiectul nu are model) |
| `Views/HistoryPage.xaml` | Pagina History: filtrele, lista, detaliul, exportul |
| `Views/InspectionOverlay.cs` | Poza inspectată cu harta de defecte desenată peste ea (culorile din `DefectPalette`); decodarea se face pe fir de fundal, după verificarea `StoredPng` |
| `Views/CamerasPage.xaml`, `.xaml.cs` | Pagina Cameras (file Network și Local); codul ia doar parola din casetă (`OnSaveCameraClick`) și golește caseta la salvare, la ascundere și la plecare |
| `Views/UsersPage.xaml`, `Views/SettingsPage.xaml` | Paginile Users și Settings (Settings fără `ScrollViewer` propriu: o derulează navigația; unul interior ar lua rotița mouse-ului) |
| `Views/MessageWindow.xaml` | Mesajele de la pornire și de eroare neașteptată (primește doar chei de resurse) |
| `Views/MessageBar.cs` | Bara de mesaj din pagini, vizibilă și pentru cititoarele de ecran |
| `Views/Converters.cs` | Convertoarele folosite în XAML |
| `Resources/Strings.resx`, `Strings.ro.resx` | Textele din interfață, engleză și română |
| `Resources/Texts.cs`, `Resources/LocExtension.cs` | `Texts.Get("Cheie")` în C#, `{loc:Loc Cheie}` în XAML; limba curentă |
| `appsettings.json` | Configurarea: connection string, limbă, temă, minute până la blocare, serverul ML (`Ml`), rădăcina de date (`Storage`) |
| `Licenta.csproj` | Pachetele proiectului (fără versiuni; ele sunt în `Directory.Packages.props`) |
| `AssemblyInfo.cs` | Tema WPF și limba neutră a resurselor |

## Teste (`Licenta.Tests/`)

| Fișier | Ce acoperă |
|---|---|
| `Auth/AuthServiceTests.cs`, `Auth/CheckSessionTests.cs` | Toate stările din `AuthService`, cu depozit și hasher false |
| `Auth/RulesTests.cs`, `Auth/SessionContextTests.cs` | Regulile de nume și parolă; sesiunea |
| `Auth/RememberedLoginServiceTests.cs`, `Integration/RememberedLoginIntegrationTests.cs` | Login-ul păstrat: fișierul criptat, înlocuirea, fișier străin / stricat / prea mare, Sign out; pe SQL Server real: ce îl încheie (dezactivare, parolă, 90 de zile), limita de 10, fără deadlock cu operațiile de Admin, token-urile niciodată în planuri, migrarea 012 pe o bază populată |
| `Storage/LastProjectStoreTests.cs`, `ViewModels/DashboardViewModelTests.cs`, `ViewModels/StartupSignInTests.cs` | Ultimul proiect și `ProjectSelection`; pagina de start; pornirea cu login-ul păstrat |
| `Users/UserAdminServiceTests.cs` | Serviciul paginii Users |
| `Ui/NavigationPolicyTests.cs` | Ce pagini vede fiecare rol |
| `Camera/NetworkCameraAddressTests.cs` | Ce adrese sunt acceptate și refuzate, forma canonică, utilizatorul și parola, adresa de conectare cu caractere ostile, `CameraSource`, `CameraOpenResult` |
| `Camera/NetworkCameraStoreTests.cs` | Depozitul camerelor: mai multe camere, nume (obligatoriu, unic, reguli), limita de 16, nimic în clar pe disc sau în log, doar Admin, păstrarea parolei doar pentru aceeași cameră, fișierul `v1`, scrierea oprită la jumătate, fișier străin / stricat / prea mare, eșecuri de disc, apeluri simultane |
| `ViewModels/CamerasViewModelTests.cs` | Pagina Cameras: adăugare cu nume obligatoriu, nume dublat, stația plină, schimbare, ștergere cu confirmare, testul (doar pentru ce e salvat), camerele locale, Operatorul, sesiunea verificată |
| `ViewModels/CameraChoiceViewModelTests.cs` | Alegerea camerei: listele după nume, alegerea ținută pe fel, camera nou adăugată, camera ștearsă, numele camerelor locale, reconectarea |
| `Camera/StationRegistrationTests.cs` | `AddLicentaStation` peste fișiere reale: două camere, un singur fișier sub rădăcina de date, supraviețuiește unei reporniri, fișier modificat pe disc |
| `Ui/ResourceFilesTests.cs` | Textele: aceleași chei în ambele limbi, cheile folosite există, niciun text scris direct în XAML |
| `Ui/` (restul) | Setările de interfață, preferințele, monitorul de inactivitate, cheile de text |
| `ViewModels/` | Câte un fișier de teste per view-model |
| `Security/BCryptPasswordHasherTests.cs` | BCrypt real, limitele de cost |
| `Data/DatabaseOptionsTests.cs` | Validarea conexiunii; verificările stricte ale depozitului |
| `App/AppStateServiceTests.cs` | Starea bazei la pornire |
| `Integration/AuthIntegrationTests.cs` | Fluxurile de autentificare pe SQL Server real |
| `Integration/AuthHardeningIntegrationTests.cs` | Atacuri: secrete în planuri, apeluri directe, umplerea jurnalului, expirări |
| `Integration/UserAdminIntegrationTests.cs` | Procedurile din migrarea 002 pe SQL Server real, inclusiv doi administratori care se dezactivează simultan |
| `Integration/UserAdminHardeningIntegrationTests.cs` | Constatările review-ului: interblocări, apeluri într-o tranzacție a apelantului, deblocarea propriului cont |
| `Integration/SqlTestDatabase.cs` | Baza de test, contul cu drepturi minime, atributele `SqlFact` / `SqlTheory`; `SearchPlansAsync` (căutarea în Query Store și în planurile păstrate; nu își găsește niciodată propriul plan), `SearchPlansPopulatedAsync` (verificarea prealabilă a testelor „secrete în planuri”; când serverul își golește planurile, `SearchCacheAtOnceAsync` rulează și caută într-un singur lot) |
| `Integration/PlanSearchIntegrationTests.cs` | Testele acestor căutări (o căutare nu se găsește pe ea însăși; căutarea într-un singur lot) |
| `Integration/MlServerIntegrationTests.cs` | Partea C# cu serverul Python real (pornire la cerere, token, job, oprire la inactivitate); rulează doar cu `LICENTA_TEST_ML` setat; atributul `MlFact`; colecția xUnit `MlServerTests` („ML server”, fără paralelism): **toate clasele `Integration/Ml*.cs` sunt în ea**, ca să pornească un singur server Python o dată |
| `Integration/MlServerCollectionTests.cs` | Verifică, doar din atribute, că orice clasă cu un `MlFact` este în colecția `MlServerTests` (rulează pe orice calculator) |
| `Ml/MlServerHostTests.cs` | Ciclul de viață al serverului ML, cu lansator și ceas false |
| `Ml/` (restul) | Clientul și canalul HTTP pe un server fals, contractele JSON, opțiunile, lansatorul (fără proces), înregistrarea serviciilor |
| `Storage/` | Validarea rădăcinii de date, `DataRootGuard`, `SafeFile` și `ProjectStore` pe foldere reale (inclusiv joncțiuni) |
| `Dataset/` | Regulile, prelucrarea imaginilor (inclusiv `Layout` față de copia de lucru reală), amprenta, `SplitPlanner`, `MaskDocument`, `MaskCodec`, pragurile, serviciile de proiecte și dataset cu depozit și stocare false |
| `Evaluation/` | Raportul (fiecare regulă de respingere), poarta antrenării, serviciul de evaluare cu depozite și client ML false; `TestReports.cs` (rapoarte de probă, exemplul din `docs/api.md`) |
| `Integration/EvaluationIntegrationTests.cs` | Procedurile din migrarea 004 pe SQL Server real: fiecare stare, drumul de la schema 3 la 4 |
| `Integration/EvaluationHardeningIntegrationTests.cs` | Atacuri: acces direct, ștampila la fiecare fel de schimbare, salvări în cursă cu schimbări, constrângeri, secrete în planuri |
| `Integration/MlEvaluationIntegrationTests.cs` | Evaluarea peste granița reală: parametrii construiți în C#, jobul rulat de serverul Python, raportul acceptat de C#; rulează doar cu `LICENTA_TEST_ML` |
| `Training/` | Metricile și intervalul (valori de referință), raportul (fiecare regulă de respingere), serviciul de antrenare cu depozit, stocare și client ML false; `TrainingTestReports.cs` (rapoarte de probă) |
| `Storage/ModelFolderTests.cs` | Folderul unui model pe disc real: ce intrări sunt recunoscute, hash, ștergere fără a urma legături |
| `Integration/TrainingIntegrationTests.cs` | Procedurile din migrările 005 și 006 pe SQL Server real: fiecare stare, poarta antrenării, Champion / Challenger, lease-ul (rulare vie, reînnoire, pornire refuzată), rularea fără rată de ratări, `_Complete` trimis din nou, drumul de la schema 4 la 5, de la 5 la 6 și de la 9 la 10 |
| `Integration/TrainingHardeningIntegrationTests.cs` | Atacuri: acces direct, apeluri simultane, constrângeri, secrete în planuri; lease-ul: curse între reînnoire, pornire, închidere și listă, contul pornitor dezactivat sau retrogradat |
| `Integration/MlTrainingIntegrationTests.cs` | Antrenarea peste granița reală: parametrii construiți în C#, jobul rulat de serverul Python cu modelele reale (2 părți, 2 epoci), raportul și fișierele acceptate de C#; rulează doar cu `LICENTA_TEST_ML` |
| `Inspection/` | Serviciul de inspecție cu depozit, stocare și client ML false (fiecare stare, ordinea fișiere – bază, reîncercările, firul pe care se scrie), exportul CSV, `StoredPng`; `InspectionTestData.cs` (date de probă) |
| `Feedback/FeedbackServiceTests.cs`, `Retraining/RetrainingServiceTests.cs` | Serviciile de feedback și de re-antrenare cu depozite, stocare și client ML false: fiecare stare, ordinea fișiere – bază, curățenia, anularea în fiecare etapă, închiderea re-antrenării pe orice ieșire; retragerea unui feedback (ordinea rând – fișiere, fiecare refuz, răspunsuri stricate) |
| `ViewModels/InspectionViewModelFeedbackTests.cs`, `ViewModels/TrainingViewModelRetrainingTests.cs` | Cardul de feedback și cardul de re-antrenare (inclusiv pornirea automată, cu ordinea continuărilor din WPF); „Undo” cu întrebarea de confirmare; rândul ales care rămâne în listă peste 500 de rezultate |
| `Fakes/FakeFeedbackRepository.cs`, `Fakes/FakeFeedbackService.cs`, `Fakes/FakeRetrainingService.cs` | Depozitul și serviciile false ale pasului 8 (`FakeRetrainingTrigger` este în ultimul) |
| `Integration/InspectionIntegrationTests.cs` | Procedurile din migrarea 007 pe SQL Server real: fiecare stare, Operator și Admin, păstrarea celor mai noi rânduri, o singură înregistrare per cheie, zona de interes blocată de un model, drumul de la schema 6 la 7 |
| `Integration/InspectionHardeningIntegrationTests.cs` | Atacuri: acces direct, apeluri simultane, constrângeri, secrete în planuri |
| `Integration/FeedbackIntegrationTests.cs` | Procedurile din migrarea 009 pe SQL Server real: fiecare stare, cele trei rezultate ale unei poze confirmate (niciodată în test), coada și pragul, **regula de promovare** (Challenger mai slab nepromovat, mai bun promovat), promovarea întreruptă care lasă Champion-ul intact, drumul de la schema 8 la 9; **retragerea unui feedback** (migrarea 011): fiecare stare, cine are voie, poza luată de o re-antrenare, poza și adnotarea chiar șterse, rândul rescris spre altă poză (refuzat), coada și amprenta după retragere, păstrarea celor 1 000 de rânduri, retragerea trimisă din nou (același succes, niciodată un feedback dat între timp), poza din datasetul unei antrenări reușite (refuzată), drumul de la schema 10 la 11; `FeedbackTestKit` |
| `Integration/FeedbackHardeningIntegrationTests.cs` | Atacuri: acces direct, promovarea și retragerea întrerupte (nimic scris), apeluri simultane (inclusiv două retrageri cu un feedback nou și retrageri cu `Begin` și pornirea unei antrenări), secrete în planuri |
| `Integration/MlModelEvaluationIntegrationTests.cs` | Jobul `model_evaluation` pe serverul Python real, citit cu `ModelEvaluationJson` (cere `LICENTA_TEST_ML`) |
| `Integration/MlInferenceIntegrationTests.cs`, `Integration/MlInspectionIntegrationTests.cs` | Inspecția peste granița reală: sesiunea deschisă de C# pe serverul Python cu un model antrenat acolo, predicția, închiderea; serviciul de inspecție cap-coadă; rulează doar cu `LICENTA_TEST_ML` |
| `Integration/DatasetIntegrationTests.cs` | Procedurile din migrarea 003 pe SQL Server real: fiecare stare din contract |
| `Integration/DatasetHardeningIntegrationTests.cs` | Atacuri și invariante: acces direct la tabele, `Split` nemodificabil, grupuri, curse între apeluri simultane |
| `Integration/CapturingAuthRepository.cs` | Reține ce trimite clientul, pentru testul cu planurile |
| `Fakes/` | Servicii, depozite, localizator, navigator și ceas false; pentru ML: `FakeMlServerHost`, `FakeMlClient`, `FakeMlServerLauncher` (cu `FakeMlServerProcess`); pentru evaluare: `FakeEvaluationRepository`, `FakeDatasetEvaluationService`; pentru antrenare: `FakeTrainingRepository`, `FakeTrainingService`, `FakeSystemAwake`; `DispatcherLikeContext` rulează un test de view-model cu ordinea continuărilor din WPF (fiecare într-un pas separat) |

## Vreau să schimb… → merg la…

| Cerință | Fișier |
|---|---|
| Numărul de încercări, durata pauzei, expirarea sesiunii, costul BCrypt | Valorile implicite din `INSERT INTO dbo.AuthSettings` în `db/migrations/001_auth.sql`; pe o bază existentă, rândul din `dbo.AuthSettings` |
| Regulile de nume de utilizator | `Licenta.Core/Auth/UsernameRules.cs` **și** `internal.ufn_NormalizeUsername` din migrare; trebuie să rămână identice |
| Regulile de parolă | `Licenta.Core/Auth/PasswordRules.cs` (doar pe client) |
| Login-ul păstrat pe calculator (cât ține, ce îl încheie, unde stă) | `docs/auth.md` („Login păstrat pe calculator”), `db/migrations/012_remembered_login.sql` (o regulă nouă: migrare nouă), `Licenta.Core/Auth/RememberedLoginService.cs`; pornirea: `ViewModels/StartupSignIn.cs` și `App.xaml.cs` |
| Proiectul ales la deschiderea paginilor | `ProjectSelection` în `ViewModels/ProjectsViewModel.cs`, `Storage/LastProjectStore.cs` |
| O procedură stocată sau un tabel | `db/migrations/` (migrare nouă: bazele instalate nu se modifică altfel; regulile sunt în `db/README.md`), apoi `docs/auth.md`, interfața și implementarea din `Licenta.Core/Data/`, lista `AllProcedures` din `Integration/UserAdminHardeningIntegrationTests.cs` |
| Ce pagini vede un rol | `Licenta.Core/Ui/NavigationPolicy.cs` (și testul lui) |
| O pagină nouă în meniu | `AppPage` și `NavigationPolicy` în `Ui/NavigationPolicy.cs`, cheia `Nav_…` în `Ui/TextKeys.cs` și în resurse, view-model în `Licenta.Core/ViewModels/`, pagina în `Licenta/Views/`, `PageMap` din `Views/ShellWindow.xaml.cs`, înregistrările din `ServiceCollectionExtensions.cs` și `App.xaml.cs` |
| Ce face pagina Users | `Licenta.Core/ViewModels/UsersViewModel.cs`, `Licenta.Core/Users/UserAdminService.cs`; aspectul în `Licenta/Views/UsersPage.xaml` |
| Blocarea la inactivitate | Durata: `Ui:AutoLockMinutes` în `appsettings.json` (1–60). Logica: `ShellViewModel` (`LockIfIdle`, `UnlockAsync`, `RunWatchAsync`). Ce se consideră activitate: `OnPreProcessInput` din `Views/ShellWindow.xaml.cs` |
| Cât de des se verifică sesiunea pe server | `ShellViewModel.WatchInterval` și `SessionCheckEveryTicks` |
| O lucrare lungă care nu trebuie să-și piardă sesiunea cu ecranul blocat | `ISessionGuard.KeepSessionAlive` (`ShellViewModel`); folosit în `TrainingViewModel.StartTrainingAsync`; regula este în `docs/auth.md` |
| Ce se întâmplă când sesiunea se încheie în timpul unei antrenări (blocare în loc de ieșire, înregistrarea după deblocare) | `ShellViewModel.AskSessionAsync` și `RenewSessionAsync`; `TrainingService.CloseCallAsync` / `AwaitSessionAsync`; regula este în `docs/antrenare.md`, „O antrenare nu este oprită de nicio limită de timp”, și în `docs/auth.md` |
| O singură antrenare pe proiect: durata lease-ului, cât de des se reînnoiește | 60 de secunde în `usp_TrainingRuns_Start`, `_Heartbeat` și `_List` din `db/migrations/006_training_lease.sql` (migrare nouă); `TrainingRules.LeaseRenewInterval` (15 s) și `RunLease` din `Training/TrainingService.cs`; textele rulării („în altă fereastră”, „întreruptă”) în `TrainingTexts.RunState` |
| Calculatorul nu trebuie să intre în repaus în timpul unei lucrări | `ISystemAwake.KeepAwake()` (`Licenta/Services/SystemAwake.cs`); folosit în `TrainingViewModel.StartTrainingAsync` |
| O încărcare din pagină care nu trebuie pierdută când pagina este ocupată | `DatasetPageViewModel.WhenIdleAsync`, apoi `RunAsync` (exemplu: `TrainingViewModel.LoadChosenDetailAsync`) |
| Ce face login-ul, logout-ul, crearea de conturi | `Licenta.Core/Auth/AuthService.cs` |
| După câte minute fără activitate se oprește serverul ML | `Ml:IdleShutdownMinutes` în `appsettings.json` (1–120) |
| Unde este căutat serverul ML (folderul cu `.venv`) | `Ml:ServerDirectory` în `appsettings.json`; relativ la executabil |
| Cât poate dura pornirea serverului ML | `Ml:StartupTimeoutSeconds` (5–300) |
| Unde stau imaginile și modelele pe disc | `Storage:DataRoot` în `appsettings.json`; așezarea fișierelor unui proiect: `ProjectPaths` din `Licenta.Core/Storage/ProjectStore.cs` |
| Ce rădăcină de date este acceptată la pornire | `Licenta.Core/Storage/DataRootGuard.cs` |
| O limită a importului (mărimea fișierului, pixeli, lungimi de nume, procentul de test, numărul de tipuri de defecte) | `DatasetRules` din `Licenta.Core/Dataset/DatasetModels.cs` **și** constrângerile / verificările din `db/migrations/` (migrare nouă); trebuie să rămână identice; întâi `docs/dataset.md` |
| Ce formate de imagine sunt acceptate | `ImageFormat` și `ImageProcessor.ToFormat`, `ProjectPaths.Extension`, constrângerea `CK_Images_Format` (migrare nouă), lista din `Services/FilePicker.cs` și din `DatasetService.ImageExtensions` |
| Cum se face copia de lucru 512×512 (ROI, orientare, completare) | `Licenta.Core/Dataset/ImageProcessor.cs` |
| Cum se împart imaginile între antrenare și test, ce înseamnă „aproape-duplicat” | `Licenta.Core/Dataset/SplitPlanner.cs` (`NearDuplicateBits`, `MaxGroupSize`) și `PerceptualHash`; întâi `docs/dataset.md` |
| Ce face importul pas cu pas, ce se întâmplă la o eroare | `DatasetService.ImportAsync` și `ImportOneAsync` |
| Unealta Brush: cum se desenează, anulare / refacere | Logica: `Licenta.Core/Dataset/MaskDocument.cs`. Mouse, zoom, culori: `Licenta/Views/MaskCanvas.cs` |
| Ce face pagina Projects / Dataset | `Licenta.Core/ViewModels/ProjectsViewModel.cs` / `DatasetViewModel.cs`; aspectul în `Licenta/Views/ProjectsPage.xaml` / `DatasetPage.xaml` |
| O procedură a proiectelor sau a datasetului | `docs/dataset.md`, apoi o migrare nouă în `db/migrations/`, `Data/IDatasetRepository.cs` și `Data/SqlAuthRepository.Dataset.cs`, lista `AllProcedures` din `Integration/UserAdminHardeningIntegrationTests.cs` |
| Un prag al unei verificări (neclaritate, expunere, duplicate, măști, diversitate, estimare) | `docs/evaluare-dataset.md`, apoi constanta din `ml/licenta_ml/dataset_quality/quality.py`, `quantity.py`, `diversity.py` sau `estimate.py` (și testul ei) |
| O verificare nouă a datasetului (un cod nou de constatare) | `docs/evaluare-dataset.md` (tabelul grupei), verificarea în `ml/licenta_ml/dataset_quality/`, cazul din `Licenta.Core/ViewModels/EvaluationTexts.cs`, cheile `Eval_F_<cod>` și `Eval_A_<cod>` în `Ui/TextKeys.cs` și în ambele fișiere de resurse (un test compară documentul cu `EvaluationTexts`) |
| Cum se calculează scorul și verdictul | `docs/evaluare-dataset.md`, „Scorul”; `ml/licenta_ml/dataset_quality/scoring.py`; limitele verdictului sunt și în `EvaluationLimits.ScoreCap` și în constrângerile din migrarea 004 |
| Pragurile implicite ale unui proiect (100 poze OK, 30 pe tip, țintă 99%) | `QualityThresholds.Default` și `DatasetRules` din `Licenta.Core/Dataset/DatasetModels.cs` **și** valorile implicite / constrângerile din `db/migrations/` (migrare nouă) |
| Ce face evaluarea pas cu pas în aplicație, ce se întâmplă la o eroare | `Licenta.Core/Evaluation/DatasetEvaluationService.cs` (`EvaluateAsync`, `ReadDatasetAsync`) |
| Ce trimite aplicația serverului pentru o evaluare | `DatasetEvaluationService.BuildParameters`; întâi `docs/api.md` și `ml/licenta_ml/dataset_quality/params.py` |
| Când este blocată antrenarea | `TrainingGate` din `Licenta.Core/Evaluation/EvaluationModels.cs`; `docs/evaluare-dataset.md`, „Poarta antrenării” |
| Ce intră în ștampila datasetului (ce face o evaluare „depășită”) | `internal.ufn_DatasetStamp` (migrare nouă) și `docs/evaluare-dataset.md`; în pagina Dataset, `MarkEvaluationOutdated` |
| Ce arată fila Evaluation | `Licenta.Core/ViewModels/DatasetViewModel.Evaluation.cs`; aspectul în `Licenta/Views/DatasetPage.xaml`; textele constatărilor în `EvaluationTexts.cs` |
| Backbone-ul sau fișierul lui de ponderi | Constantele din `ml/licenta_ml/models/backbone.py` (nume, adresă cu revizie fixată, mărime, SHA-256) și rețeaua din `wide_resnet.py`; întâi `docs/api.md`, „Ponderile backbone-ului” |
| Un fișier de ponderi preantrenate (altă revizie, alt encoder) | Intrarea din `ml/licenta_ml/models/pretrained.py` (adresă, mărime, SHA-256, licență), apoi `.\ml\setup.ps1`; întâi `docs/api.md`, „Ponderile preantrenate ale rețelelor de segmentare” |
| Regula pragului aleasă implicit (automată sau limita de ratări), opțiunile din pagină | `TrainingRules.Default` și `TrainingSettings.IsAutomatic` din `Licenta.Core/Training/TrainingModels.cs`; opțiunile: `IsAutomaticThreshold` / `IsMissRateLimited` din `ViewModels/TrainingViewModel.cs` și `Views/TrainingPage.xaml`; coloana `TrainingRuns.MaxMissRatePermille` (`NULL` = automată) din migrarea 010; `docs/antrenare.md` |
| De câte ori și la ce intervale se trimite din nou înregistrarea unui model când baza nu răspunde | `TrainingRules.RecordRetryDelays` și `CompleteAsync` din `Training/TrainingService.cs`; ce erori se repetă: `SqlAuthRepository.IsTransientSqlError` și `DataAccessException.IsTransient`; recunoașterea repetării: `usp_TrainingRuns_Complete` din migrarea 010 (migrare nouă); `docs/antrenare.md`, „Limite cunoscute” |
| Câte părți și câte epoci are o antrenare, seed-ul și rata de ratări implicite | `TrainingRules` din `Licenta.Core/Training/TrainingModels.cs`; limitele acceptate de server: `ml/licenta_ml/training/params.py`; întâi `docs/api.md` |
| Rețeta de antrenare a segmentării (rată de învățare, lot, augmentare, oprire timpurie, pierderea și `dice_present_only`) | `SegmentationRecipe`, `segmentation_loss` și restul din `ml/licenta_ml/training/segtrain.py`; augmentarea în `training/data.py`; întâi `docs/antrenare.md`, „Precizări de implementare” |
| Cum se alege rețeaua finală de segmentare (bucata de validare ținută deoparte, cea mai bună epocă) | `_segmentation_final` din `ml/licenta_ml/training/pipeline.py`, `train_network` din `training/segtrain.py`, `inner_split` din `training/folds.py`; motivul este în `docs/antrenare.md`, „Oprirea timpurie” |
| Cum arată rândurile din listele paginii Training (rupere pe rânduri, culoarea pe rândul selectat) | Stilurile `ListTitleText`, `ListSecondaryText`, `ListErrorText` din `Licenta/Views/TrainingPage.xaml` |
| PatchCore (straturi, mărimea băncii de memorie, coreset, scor) | `ml/licenta_ml/models/patchcore.py`; după orice schimbare, validarea pe MVTec AD cu `ml/licenta_ml/tools/validate_patchcore.py` |
| Trăsăturile meta-modelului, regularizarea lui | `ml/licenta_ml/training/segtrain.py` (trăsăturile unei rețele), `training/meta.py` |
| Cum se alege pragul de decizie (regula automată sau limita de ratări) | `choose_balanced_threshold` și `choose_threshold` din `ml/licenta_ml/training/metrics.py`; ce regulă se aplică: `training/params.py` (`max_miss_rate_permille` `null` = automat) și `training/pipeline.py`; alegerea din pagină: `TrainingViewModel`, `TrainingRules.Default`; regula este în `docs/antrenare.md` |
| Ratele din tabelul pragului (`validation.tradeoff`), de la ce procent de piese bune respinse apare avertismentul | Ratele: `threshold_tradeoff` din `ml/licenta_ml/training/metrics.py` (întâi `docs/api.md`); citirea strictă: `Licenta.Core/Training/TrainingReportJson.cs` (de la 0.10.0 cere exact aceleași rate, `TradeoffRatesPermille`: se schimbă odată cu serverul); limita avertismentului: `TrainingRules.FalseRejectWarningPercent`; afișarea: `TrainingViewModel` (`FalseRejectWarningText`, `TradeoffRows`) și `Licenta/Views/TrainingPage.xaml` |
| Cum se combină hărțile celor două rețele de segmentare, când decide o singură rețea un tip de defect | `SegmentationFusion` din `ml/licenta_ml/training/artifacts.py` (regula pe pixel), `choose_fusion_networks` și `SINGLE_NETWORK_MARGIN` din `training/metrics.py` (alegerea, pe numărători out-of-fold adunate în `training/pipeline.py`); întâi `docs/antrenare.md`, „Harta comună” |
| Ce face antrenarea pas cu pas pe server, o etapă nouă, un cod de eșec nou | `ml/licenta_ml/training/pipeline.py`; etapele și codurile sunt și în `docs/api.md`, `Ml/MlContracts.cs` (`MlApi`), `TrainingStage` / `TrainingErrorCodes` și `ViewModels/TrainingTexts.cs` |
| Ce face antrenarea pas cu pas în aplicație, ce se întâmplă la o eroare sau la anulare | `Licenta.Core/Training/TrainingService.cs` (`TrainAsync`) |
| Ce trimite aplicația serverului pentru o antrenare | `TrainingService.BuildParameters`; întâi `docs/api.md` și `ml/licenta_ml/training/params.py` |
| Ce conține raportul unei antrenări, o regulă de validare a lui | `docs/api.md`, apoi `ml/licenta_ml/training/pipeline.py` și `Licenta.Core/Training/TrainingReportJson.cs` |
| Când se afișează „ținta este atinsă”, intervalul de încredere | `Licenta.Core/Training/TrainingMetrics.cs` (`TargetSupported`); afișarea în `TrainingViewModel` |
| Ce fișiere are un model și unde stau | `ProjectPaths` din `Licenta.Core/Storage/ProjectStore.cs` și `ml/licenta_ml/training/artifacts.py`; întâi `docs/antrenare.md`, „Fișierele unui model” |
| Câte modele și câte rulări se păstrează, cine devine Champion | Procedurile din `db/migrations/005_training.sql` și `006_training_lease.sql` (migrare nouă); `docs/antrenare.md` |
| Ce face o inspecție pas cu pas (ordinea fișiere – bază, reîncercări, ce oprește un lot) | `Licenta.Core/Inspection/InspectionService.cs`; întâi `docs/inspectie.md` |
| Ce se înregistrează în istoric, cine are voie, câte inspecții se păstrează | `db/migrations/007_inspections.sql` (migrare nouă), `InspectionDbRules` din `Data/IInspectionRepository.cs`; `docs/inspectie.md` |
| Cum se comportă camera la inspecție (previzualizare, „Record”, înregistrarea automată la interval, cadre proaste) | `ViewModels/InspectionViewModel.cs` (`RunCameraAsync`, `AutoRecordSeconds`); `InspectionRules.MaxUnusableFrames`, `MaxAutoRecordSeconds` |
| Unde se păstrează intervalul de înregistrare automată, cine îl poate schimba, limitele lui | `db/migrations/008_inspection_auto_record.sql` (migrare nouă), `InspectionDbRules.MaxAutoRecordSeconds`; scrierea: `InspectionService.SetAutoRecordAsync`, apelată din `InspectionViewModel.SaveAutoRecordAsync` la pornirea camerei; afișarea la alegerea proiectului: `OnSelectedProjectChanged` |
| O singură copie a aplicației pe calculator | `Licenta.Core/Ui/SingleInstance.cs`, folosit în `Licenta/App.xaml.cs` (`Configure`); `Ui:AllowMultipleInstances` în `Ui/UiOptions.cs` (doar pentru probe) |
| Ce se întâmplă când se cere o antrenare cât rulează o inspecție | `Licenta.Core/Inspection/InspectionActivity.cs` (marcat de `InspectionService.OpenAsync`), întrebat în `Training/TrainingService.cs` (`InspectionHoldsTheCard`) |
| Sesiunea de inspecție de pe server (încărcare, încălzire, limita de timp, ce întoarce o predicție) | `ml/licenta_ml/inference/engine.py`; endpoint-urile în `ml/licenta_ml/server/app.py`; întâi `docs/api.md`, „Inferența (Pasul 7)” |
| Cum arată harta de defecte peste poză | `Licenta/Views/InspectionOverlay.cs`; culorile: `DefectPalette` din `Views/MaskCanvas.cs` |
| Filtrele și paginarea istoricului | `ViewModels/HistoryViewModel.cs`, `usp_Inspections_List` din `db/migrations/007_inspections.sql` |
| Coloanele exportului CSV | `Licenta.Core/Inspection/InspectionCsv.cs` |
| Când nu se blochează singură fereastra | `IUserActivity.HoldActive()` (`Ui/UiAbstractions.cs`), numărat în `ViewModels/ShellViewModel.cs`; acum îl cere doar inspecția |
| Când se poate schimba zona de interes a unui proiect | `usp_Projects_SetRoi` din `db/migrations/007_inspections.sql` (migrare nouă) |
| Ce se întâmplă la un feedback OK / NOK (verificări, fișiere, ce face cu masca) | `Licenta.Core/Feedback/FeedbackService.cs`; întâi `docs/feedback.md` |
| Când este refuzată o poză confirmată (aceeași poză, aproape identică cu una de test), limitele, câte rânduri de feedback se păstrează | `usp_Feedback_Add` din `db/migrations/009_feedback_retraining.sql` (migrare nouă), `FeedbackDbRules` din `Data/IFeedbackRepository.cs` |
| Cine poate retrage un feedback, până când și ce se șterge | `usp_Feedback_Undo` din `db/migrations/011_feedback_undo.sql` (migrare nouă); `FeedbackService.UndoAsync`; butonul și mesajele: `ViewModels/InspectionViewModel.Feedback.cs`; întâi `docs/feedback.md` |
| Câte rezultate păstrează lista paginii Inspection și de ce rămâne rândul ales | `MaxListedResults` și `RemoveOldestResult` din `ViewModels/InspectionViewModel.cs` |
| **Regula de promovare** Challenger – Champion | `usp_Retraining_Complete` din `db/migrations/009_feedback_retraining.sql` (migrare nouă; regula este și constrângerea `CK_Retrainings_Decision`); `docs/feedback.md` |
| Pragul de poze confirmate (valoarea implicită, limitele) | `Projects.RetrainThreshold` și `usp_Retraining_SetThreshold` din migrarea 009 (migrare nouă), `RetrainingRules` din `Retraining/RetrainingModels.cs`; câmpul din pagină: `ViewModels/TrainingViewModel.Retraining.cs` |
| Pașii unei re-antrenări, ce stare întoarce fiecare eșec | `Licenta.Core/Retraining/RetrainingService.cs`; întâi `docs/feedback.md` |
| Când pornește singură o re-antrenare | `ViewModels/TrainingViewModel.Retraining.cs` (`CheckAsync`, `IsFreeForAutomaticStart`); cine o cere: bucla din `ViewModels/ShellViewModel.cs`, `ViewModels/InspectionViewModel.cs` (după oprirea unei inspecții) și `InspectionViewModel.Feedback.cs` (după un feedback) |
| Cardul de feedback și Brush-ul rapid | `ViewModels/InspectionViewModel.Feedback.cs`; aspectul în `Licenta/Views/InspectionPage.xaml` |
| Cum este măsurat din nou Champion-ul | `ml/licenta_ml/retraining/evaluate.py` și `measure_test` din `ml/licenta_ml/training/pipeline.py`; `docs/api.md`, „Tipul `model_evaluation` (Pasul 8)”; partea C#: `Retraining/ModelEvaluationJson.cs` |
| O procedură a feedback-ului sau a re-antrenării | `docs/feedback.md`, apoi o migrare nouă, `Data/IFeedbackRepository.cs` și `Data/SqlAuthRepository.Feedback.cs`, lista `AllProcedures` din `Integration/UserAdminHardeningIntegrationTests.cs` |
| O procedură a antrenării sau a modelelor | `docs/antrenare.md`, apoi o migrare nouă, `Data/ITrainingRepository.cs` și `Data/SqlAuthRepository.Training.cs`, lista `AllProcedures` din `Integration/UserAdminHardeningIntegrationTests.cs` |
| Ce arată pagina Training | `Licenta.Core/ViewModels/TrainingViewModel.cs`; aspectul în `Licenta/Views/TrainingPage.xaml`; textele și formatele în `ViewModels/TrainingTexts.cs` |
| Camera (ce dispozitiv, cum se citește) | `Licenta/Services/OpenCvCameraService.cs`; ce face aplicația cu un cadru: `DatasetService.ImportFrameAsync` |
| Camera de rețea: ce adrese sunt acceptate, utilizator și parolă | `Licenta.Core/Camera/NetworkCameraAddress.cs`; întâi `docs/camera-retea.md` |
| Camerele de rețea: unde și cum se păstrează, cine le poate schimba, câte, regulile numelui | `Licenta.Core/Camera/NetworkCameraStore.cs` (fișierul, `MaxCameras`, `NetworkCameraNames`, regula parolei, verificarea de Admin), `Licenta/Services/DpapiSecretProtector.cs` |
| Camera de rețea: limitele de timp, câte reconectări, când este declarată pierdută | constantele din `Licenta/Services/OpenCvCameraService.cs` (`NetworkOpenTimeout`, `NetworkReadTimeout`, `MaxReconnects`, `ReconnectPause`, `MaxFailedReads`); se probează cu `tools/rtsp-test/probe` |
| Pagina Cameras (adăugare, editare, test, ștergere, camerele locale) | `ViewModels/CamerasViewModel.cs`, `Licenta/Views/CamerasPage.xaml` și `.xaml.cs`; locul în meniu: `NavigationPolicy` și `PageMap` din `Views/ShellWindow.xaml.cs` |
| Numele cu care apar camerele locale | `Licenta/Services/LocalCameraList.cs` (ce dă Windows), `CameraChoiceViewModel.BuildLocal` (cameră fără nume, nume dublate) |
| Alegerea felului și a camerei, mesajele camerei din Dataset și Inspection | `ViewModels/CameraChoiceViewModel.cs`; în pagini: `DatasetViewModel.OpenCameraAsync` / `WatchCameraAsync`, `InspectionViewModel.RunCameraAsync`; lista „Which camera” în `DatasetPage.xaml` și `InspectionPage.xaml` |
| O probă cu un flux RTSP fără cameră IP | `tools/rtsp-test/README.md` |
| Când pornește, când se oprește și când este repornit serverul ML | `Licenta.Core/Ml/MlServerHost.cs`; limita de căderi: `MaxFailuresInWindow`, `FailureWindow` |
| Cum este pornit procesul Python (argumente, variabile de mediu, token) | `Licenta.Core/Ml/ProcessMlServerLauncher.cs` și `ml/licenta_ml/server/config.py`; întâi `docs/api.md` |
| Un endpoint nou al serverului ML | `docs/api.md`, apoi `ml/licenta_ml/server/app.py` și `schemas.py`, apoi `Ml/MlContracts.cs` (tipul și `MlJsonContext`) și `Ml/MlClient.cs` |
| Un tip nou de job | `docs/api.md`, apoi o funcție și un model de parametri înregistrate în `ml/licenta_ml/server/job_kinds.py`; din C# se pornește cu `IMlClient.RunJobAsync` |
| Un cod de eroare nou al serverului ML | `docs/api.md`, `ml/licenta_ml/server/errors.py`, maparea din `MlHttpChannel.CreateFailureAsync`; mesajul pentru utilizator: `TextKeys.ForMlError` |
| Ce pagini pornesc serverul ML din timp | `OnNavigatedToAsync` din view-model-ul paginii (`ViewModels/TrainingViewModel.cs`, `ViewModels/InspectionViewModel.cs`): apel `IMlServerHost.Prestart()` |
| Ce arată pagina de start | `Licenta.Core/ViewModels/DashboardViewModel.cs`; aspectul în `Licenta/Views/DashboardPage.xaml` |
| Ce arată și ce verifică cardul ML environment | `Licenta.Core/ViewModels/MlEnvironmentViewModel.cs`; aspectul în `Licenta/Views/SettingsPage.xaml` |
| O dependență Python | `ml/pyproject.toml` (versiune exactă), apoi regenerarea `ml/requirements.lock` cu `pip-compile --generate-hashes` (comanda exactă este în antetul fișierului) și `pip-audit` |
| Un rol nou | `Auth/Role.cs`, `Auth/RoleNames.cs`, constrângerea `CK_Users_Role` și verificările de rol din proceduri |
| Connection string-ul | `Licenta/appsettings.json`; local, `appsettings.Local.json` lângă executabil (ignorat de git) |
| Ce conexiuni sunt acceptate | `Licenta.Core/Data/DatabaseOptionsValidator.cs` |
| Un text din interfață | `Licenta/Resources/Strings.resx` și `Strings.ro.resx`, aceeași cheie în ambele; dacă este folosit din C#, și constanta din `Licenta.Core/Ui/TextKeys.cs` |
| Limba și tema implicite (ecranul de login, utilizatorii care nu au ales) | `Ui:Language` (`en` sau `ro`) și `Ui:Theme` (`Light` sau `Dark`) în `appsettings.json` |
| Cum se aplică limba și tema | `Licenta/Services/AppearanceService.cs`; limba curentă stă în `Licenta/Resources/Texts.cs`, nu în cultura firului |
| O limbă nouă | `AppLanguage` și `PreferenceNames` în `Licenta.Core/Ui/`, un fișier `Strings.<cod>.resx`, constrângerea `CK_UserPreferences_Language` (migrare nouă), `SettingsViewModel` |
| Aspectul unei ferestre sau pagini | `Licenta/Views/<Nume>.xaml`; stilurile comune sunt în `Licenta/App.xaml` |
| Ce se întâmplă la pornire (bază inaccesibilă, prima rulare) | `Licenta/App.xaml.cs`, metodele `Configure` și `StartAsync` |
| Ce servicii există și cât trăiesc | `Licenta/App.xaml.cs`, metoda `BuildHost`; `Licenta.Core/ServiceCollectionExtensions.cs` |
| Unde și cât se păstrează logul | `Licenta/App.xaml.cs`, metoda `InitializeLogging` |
| Un mesaj de log din servicii | `Licenta.Core/Logging/CoreLog.cs` |
| Versiunea unui pachet NuGet | `Directory.Packages.props` |
| Un pachet nou | `Directory.Packages.props` (versiunea) și `.csproj`-ul proiectului (referința) |
| Ce fișiere nu ajung în repo | `.gitignore`, secțiunea „Proiect Licenta” de la final |
| Schema aplicației | `docs/flux-aplicatie.md`, apoi `node tools/check-mermaid/check.js docs/flux-aplicatie.md` |
| Ce conține un pas sau o decizie de arhitectură | `docs/plan.md` |
| Cum se execută un pas (ordinea verificărilor, commit, push) | `.claude/skills/pas/SKILL.md` |

## Unde vor sta lucrurile care încă nu există

Orientativ, ca fișierele noi să ajungă de la început la locul lor; detaliile sunt în
`docs/plan.md`. Se înlocuiește cu căile reale pe măsură ce apar.

| Zonă | Loc planificat | Pas |
|---|---|---|
| (nimic: toate zonele planificate există) | | |

## Comenzi

Toate comenzile de build, test și verificare sunt în `CLAUDE.md`, secțiunea „Comenzi”.
