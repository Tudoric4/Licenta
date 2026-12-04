# Antrenarea inițială — proiectare și contract

Document de referință pentru Pasul 6. Partea Python (`ml/licenta_ml/models`,
`ml/licenta_ml/training`), partea SQL (`db/migrations/005_training.sql`) și partea C#
(`Licenta.Core/Training`, `Licenta.Core/Data`) se scriu după acest contract. Dacă una dintre
ele trebuie să devieze, se corectează întâi documentul. Forma cererii și a răspunsului
jobului este în `docs/api.md`, „Tipul `training`”.

## Ce face

Un Admin apasă „Start training” în pagina Training. Aplicația verifică poarta antrenării,
citește datasetul din bază, îl trimite serverului ML (chei, etichete, părți), serverul
antrenează cele trei modele și meta-modelul, măsoară rezultatul **doar pe setul fix de test**
și scrie fișierele modelului pe disc. Aplicația validează raportul și îl înregistrează în
bază. Primul model reușit al unui proiect devine **Champion v1**.

## Reguli care nu se negociază

1. **Setul fix de test nu intră în nimic care seamănă cu antrenarea**: nici în banca de
   memorie PatchCore, nici în antrenarea segmentării, nici în oprirea timpurie, nici în
   meta-model, nici în alegerea pragului, nici în normalizarea trăsăturilor. Este citit o
   singură dată, la sfârșit, de modelele deja fixate.
2. **Meta-modelul și pragul se obțin doar din predicții out-of-fold** pe partea de antrenare:
   fiecare imagine de antrenare este prezisă de modele care nu au văzut-o (nici pe ea, nici
   vreo imagine din grupul ei de aproape-duplicate).
3. **Nu se afișează o acuratețe care nu a fost măsurată pe setul de test**, iar „ținta este
   atinsă” se afișează doar dacă limita de jos a intervalului de încredere o susține.
4. Ponderile se scriu și se citesc doar ca `safetensors`; meta-modelul ca JSON. Niciun pickle.
5. Modelele se antrenează pe rând; pe placa video cu precizie mixtă; memoria plăcii se
   eliberează între modele și la sfârșitul jobului, oricum s-ar termina el.
6. Totul poate fi anulat (verificare la fiecare lot) și raportează progres.
7. Același seed și aceleași date dau aceeași împărțire în părți și aceeași ordine a datelor.
   (Pe placa video rezultatele numerice pot diferi ușor între două rulări; se notează.)

## Modelele

Toate trei văd copia de lucru întreagă, 512×512 RGB (cu completarea ei neagră), și întorc
rezultate în aceeași geometrie. Definițiile rețelelor sunt scrise în proiect, fără pachetele
`timm`, `torchvision` și `segmentation_models_pytorch` (decizia utilizatorului, ca la Pasul 5);
ponderile preantrenate sunt fișiere `safetensors` descărcate de `ml/setup.ps1` de la o revizie
fixată și verificate prin SHA-256. Serverul nu accesează rețeaua.

| Model | Rol | Antrenat pe |
|---|---|---|
| **PatchCore** | Detectează „ceva neobișnuit”, fără să știe ce: bancă de memorie cu peticele pozelor OK, din `layer2` + `layer3` ale WideResNet50-2 (backbone-ul de la Pasul 5), redusă prin selecție de tip coreset. Scor pe imagine și hartă de anomalie | Doar pozele OK din antrenare |
| **SegFormer** (MiT-B0) | Segmentare pe tipuri de defecte; vede contextul global | Pozele OK (mască goală) și pozele cu defect **marcate** din antrenare |
| **U-Net++** (encoder ResNet ușor) | Segmentare pe tipuri de defecte; vede detaliul local | La fel |
| **Meta-model** | Regresie logistică regularizată peste scorurile celor trei; decide OK / DEFECT | Predicțiile out-of-fold ale celor trei pe toată partea de antrenare |

Precizări:

- **Clasele segmentării:** canalul 0 este fundalul; canalele 1…T sunt tipurile de defecte
  **active**, în ordinea `class_index`. Pixelii unui tip inactiv dintr-o mască sunt ignorați
  la calculul pierderii (nu sunt nici fundal, nici defect).
- **Pozele cu defect fără mască** nu intră în antrenarea segmentării (nu se știe unde este
  defectul), dar intră în predicțiile out-of-fold, în meta-model și în test, cu eticheta lor.
- **Tipul defectului** la o imagine declarată DEFECT vine din segmentare: media
  probabilităților celor două rețele, clasa cu cea mai mare arie prezisă; dacă nicio zonă nu
  este prezisă, tipul rămâne necunoscut.
- **Trăsăturile meta-modelului** (ordinea exactă este scrisă în `meta.json`): scorul PatchCore
  al imaginii; pentru fiecare rețea de segmentare, probabilitatea maximă de defect și aria
  prezisă, în total și pe fiecare tip activ. Trăsăturile sunt standardizate cu media și
  abaterea calculate pe predicțiile out-of-fold.

## Drumul unui job de antrenare

1. **Citire și verificare.** Fiecare fișier este citit prin `dataset_quality/imaging.py`
   (aceleași reguli ca la evaluare). Spre deosebire de evaluare, un fișier necitibil oprește
   jobul (`dataset_unreadable`): evaluarea actuală a spus că datasetul este în regulă, deci
   ceva s-a schimbat pe disc.
2. **Părțile validării încrucișate.** Partea de antrenare se împarte în `folds` părți (5),
   pe **grupuri** de aproape-duplicate (`images[].group`), stratificat după etichetă, cu
   seed-ul jobului. Un grup întreg stă într-o singură parte.
3. **Predicții out-of-fold.** Pentru fiecare parte k și fiecare model: modelul este antrenat
   pe celelalte părți și prezice imaginile părții k. Oprirea timpurie a segmentării folosește
   o bucată de validare luată din părțile de antrenare ale acelui model, niciodată partea k
   și niciodată testul.
4. **Meta-modelul** se antrenează pe trăsăturile out-of-fold ale tuturor imaginilor de
   antrenare.
5. **Pragul de decizie** se alege pe probabilitățile out-of-fold ale meta-modelului: cel mai
   mare prag la care rata de defecte ratate pe validare este cel mult
   `max_miss_rate_permille`. (Cu n poze cu defect, cea mai mică rată nenulă care se poate
   observa este 1/n; raportul spune câte poze au stat la baza alegerii.)
6. **Modelele finale** se antrenează pe toată partea de antrenare, cu aceeași rețetă.
7. **Testul.** Modelele finale, meta-modelul și pragul, deja fixate, prezic setul fix de
   test. Se calculează: matricea de confuzie, acuratețea, rata de defecte ratate, rata de
   rebuturi false, AUROC pe imagine, iar pe fiecare tip de defect: câte poze îl conțin, câte
   au fost declarate DEFECT, la câte tipul prezis este corect și IoU pe pixeli. Proporțiile
   au interval de încredere de 95% (Clopper–Pearson, exact).
8. **Salvare.** Fișierele se scriu în folderul de ieșire sub nume temporare și primesc numele
   final doar complete. La eșec sau anulare, serverul șterge ce a scris.

Condiții minime, verificate la începutul jobului (altfel `not_enough_data`): cel puțin
`2 × folds` poze OK de antrenare în cel puțin `folds` grupuri; cel puțin `folds` poze de
antrenare cu mască ce conține un tip activ, în cel puțin `folds` grupuri; cel puțin un tip
de defect activ; în test, cel puțin o poză OK și una cu defect.

## Fișierele unui model

Sub rădăcina de date, în `projects/<StorageKey>/models/<ModelKey>/` (ambele chei cu 32 de
cifre hexazecimale, fără cratime). `ModelKey` este generată aleator de aplicație la pornirea
antrenării. Baza păstrează cheia, nu calea (ca la imagini, `docs/dataset.md`).

| Fișier | Conținut |
|---|---|
| `patchcore.safetensors` | Banca de memorie (un singur tensor, float16). Configurația PatchCore stă în `meta.json`; proiecția aleatoare este folosită doar la alegerea coresetului, iar scorul este standardizat de meta-model, deci nu se păstrează |
| `segformer.safetensors` | Ponderile rețelei finale |
| `unetpp.safetensors` | Ponderile rețelei finale |
| `meta.json` | Versiunea formatului, versiunea `licenta_ml`, corespondența canal → `class_index`, configurația fiecărui model (mărimi de intrare, normalizare), lista ordonată a trăsăturilor, media și abaterea lor, coeficienții și termenul liber ai regresiei logistice, pragul de decizie |

Fiecare fișier are cel mult 2 GiB. SHA-256 și mărimea fiecăruia sunt întoarse de job,
recalculate de aplicație din fișierele de pe disc și păstrate în bază; la Pasul 7 serverul
compară hash-ul înainte de a încărca ceva.

## Baza de date (migrarea 005)

Regulile comune sunt cele din `docs/dataset.md` și `docs/evaluare-dataset.md`: schema `app`,
`@SessionToken binary(32)` ca prim parametru, sesiune de **Admin** verificată în bază, un
rând cu `Status tinyint` (0 Done, 1 Unauthorized, 2 InvalidInput, 4 NotFound, 5 Conflict,
6 Archived), procedurile de listare întorc rândurile în al doilea set de rezultate, parametrii
text sunt declarați cu un caracter mai lungi decât coloana, nicio procedură nu rulează într-o
tranzacție a apelantului, token-ul devine hash în primele instrucțiuni. Ordinea verificărilor:
1, 2, 4, 6, 5. Ordinea blocărilor: rândul din `dbo.Projects` (blocare de actualizare) înaintea
oricărui alt rând.

### Tabele

`dbo.TrainingRuns` — o încercare de antrenare:

| Coloană | Tip | Conținut |
|---|---|---|
| `TrainingRunId` | bigint IDENTITY (PK) | |
| `ProjectId` | int (FK `Projects`) | index pe (`ProjectId`, `TrainingRunId` DESC) |
| `State` | varchar(9) | `running`, `succeeded`, `failed`, `cancelled`, `abandoned` (colaționare binară) |
| `ModelKey` | uniqueidentifier, unic | Folderul de ieșire, ales de aplicație; GUID-ul zero este refuzat |
| `DatasetStamp` | binary(32) | Starea datasetului pe care s-a pornit |
| `EvaluationId` | bigint | Evaluarea care a deschis poarta (fără cheie externă: evaluările vechi se șterg) |
| `EvaluationVerdict` | varchar(6) | `yellow` sau `green` |
| `EvaluationWarningCount` | int ≥ 0 | **Avertismentul înregistrat** la pornirea pe galben |
| `Seed` | int ≥ 0 | |
| `MaxMissRatePermille` | smallint 0–200 | Rata de defecte ratate cerută |
| `TrainOkCount`, `TrainDefectCount`, `TestOkCount`, `TestDefectCount` | int ≥ 0 | **Numărate de bază** la pornire, sub blocarea proiectului |
| `StartedByUserId` | int (FK `Users`) | |
| `StartedAt` | datetime2(3) | |
| `FinishedAt` | datetime2(3) NULL | `NULL` exact când `State = 'running'` |
| `DurationMs` | int NULL ≥ 0 | Setat exact la `succeeded`, `failed`, `cancelled` (o rulare `abandoned` nu are durată) |
| `ErrorCode` | varchar(40) NULL | Cod stabil (litere mici ASCII, cifre, `_`), doar la `failed`; niciun text liber |
| `EngineVersion` | varchar(20) NULL | Versiunea `licenta_ml`, la `succeeded` |

Un proiect are cel mult o rulare `running` (index unic filtrat). Se păstrează cele mai noi 50
de rulări ale fiecărui proiect; cele care au un model nu se șterg cât există modelul.

`dbo.Models` — un model antrenat cu succes:

| Coloană | Tip | Conținut |
|---|---|---|
| `ModelId` | bigint IDENTITY (PK) | |
| `ProjectId` | int (FK `Projects`) | |
| `Version` | int ≥ 1 | Unic în proiect; cel mai mare + 1, nu se refolosește |
| `State` | varchar(10) | `champion`, `challenger`, `archived`; cel mult un `champion` și cel mult un `challenger` pe proiect (indexuri unice filtrate) |
| `ModelKey` | uniqueidentifier, unic | Folderul modelului |
| `TrainingRunId` | bigint, unic | Cheie externă compusă (`TrainingRunId`, `ProjectId`, `ModelKey`) către `TrainingRuns`: modelul este al proiectului și al folderului rulării lui |
| `DatasetStamp` | binary(32) | Starea datasetului pe care a fost antrenat și măsurat |
| `TestOkCount`, `TestDefectCount` | int ≥ 0 | Copiate din rulare (numărate de bază) |
| `TruePositives`, `FalseNegatives`, `FalsePositives`, `TrueNegatives` | int ≥ 0 | Pozitiv = DEFECT. Constrângeri: `TruePositives + FalseNegatives = TestDefectCount`, `FalsePositives + TrueNegatives = TestOkCount` |
| `AurocPermyriad` | smallint NULL, 0–10000 | AUROC pe imagine pe setul de test × 10000 |
| `PatchcoreSha256`, `SegformerSha256`, `UnetppSha256`, `MetaSha256` | binary(32) | |
| `PatchcoreSize`, `SegformerSize`, `UnetppSize`, `MetaSize` | bigint, 1 – 2147483648 | |
| `EngineVersion` | varchar(20) | Aceeași regulă ca la `DatasetEvaluations` |
| `Report` | nvarchar(max) | Rezultatul jobului, JSON; `ISJSON = 1`, cel mult 262144 de unități UTF-16 |
| `CreatedByUserId` | int (FK `Users`) | |
| `CreatedAt`, `UpdatedAt` | datetime2(3) | `UpdatedAt` se schimbă la schimbarea stării |

Un proiect păstrează modelul `champion`, modelul `challenger` și cele mai noi 3 modele
`archived`; cele mai vechi sunt șterse de procedura care a produs depășirea, care întoarce
cheile lor pentru ca aplicația să le șteargă folderele.

### Proceduri

| Procedură | Parametri | Rezultat | 5 = Conflict înseamnă |
|---|---|---|---|
| `usp_TrainingRuns_Start` | `@ProjectId int, @DatasetStamp binary(32), @ModelKey uniqueidentifier, @Seed int, @MaxMissRatePermille smallint` | `Status, TrainingRunId, EvaluationVerdict, TrainOkCount, TrainDefectCount, TestOkCount, TestDefectCount`; apoi (doar la 0) cheile `ModelKey` ale rulărilor abandonate de această pornire | **Poarta este închisă**: proiectul nu are nicio evaluare; cea mai nouă evaluare are altă ștampilă decât cea curentă; verdictul ei este `red`; sau `@DatasetStamp` diferă de ștampila curentă |
| `usp_TrainingRuns_Finish` | `@TrainingRunId bigint, @State varchar(10), @ErrorCode nvarchar(41), @DurationMs int` | `Status` | Rularea nu mai este `running` |
| `usp_TrainingRuns_Complete` | `@TrainingRunId bigint, @TruePositives int, @FalseNegatives int, @FalsePositives int, @TrueNegatives int, @AurocPermyriad smallint, @PatchcoreSha256 binary(32), @PatchcoreSize bigint, @SegformerSha256 binary(32), @SegformerSize bigint, @UnetppSha256 binary(32), @UnetppSize bigint, @MetaSha256 binary(32), @MetaSize bigint, @DurationMs int, @EngineVersion varchar(21), @Report nvarchar(max)` | `Status, ModelId, Version, State`; apoi (doar la 0) cheile `ModelKey` ale modelelor șterse | Rularea nu mai este `running` |
| `usp_TrainingRuns_List` | `@ProjectId int` | `Status`; apoi cel mult 50 de rânduri, cele mai noi întâi: `TrainingRunId, State, StartedAt, FinishedAt, StartedBy` (numele contului), `EvaluationVerdict, EvaluationWarningCount, Seed, MaxMissRatePermille, TrainOkCount, TrainDefectCount, TestOkCount, TestDefectCount, DurationMs, ErrorCode, ModelId, ModelVersion` (ultimele două `NULL` fără model) | — |
| `usp_Models_List` | `@ProjectId int` | `Status`; apoi modelele proiectului, versiunea cea mai mare întâi: `ModelId, Version, State, ModelKey, TrainingRunId, CreatedAt, CreatedBy, TestOkCount, TestDefectCount, TruePositives, FalseNegatives, FalsePositives, TrueNegatives, AurocPermyriad, EngineVersion, DatasetIsCurrent bit` | — |
| `usp_Models_Get` | `@ModelId bigint` | `Status`; apoi un rând cu aceleași coloane plus `ProjectId`, cele patru hash-uri, cele patru mărimi și `Report` | — |
| `usp_Models_SetChampion` | `@ModelId bigint` | `Status`; apoi (doar la 0) cheile `ModelKey` ale modelelor șterse | — |

Precizări:

- **`_Start` impune poarta antrenării în bază.** Sub blocarea de actualizare a rândului din
  `Projects` (aceeași pe care o iau toate procedurile care schimbă datasetul), calculează
  `internal.ufn_DatasetStamp`, o compară cu `@DatasetStamp` și cu ștampila celei mai noi
  evaluări a proiectului (cel mai mare `EvaluationId`) și cere verdict diferit de `red`.
  Copiază în rulare identificatorul, verdictul și numărul de avertismente ale evaluării și
  numără ea însăși pozele (`ok` / `defect` × `train` / `test`). Proiect arhivat → 6.
- `_Start` cu o rulare `running` existentă a aceluiași proiect o trece în `abandoned`
  (`FinishedAt` = acum) și îi întoarce cheia: o rulare rămasă `running` înseamnă o aplicație
  închisă în timpul antrenării; fișierele ei nu mai sunt ale nimănui. O rulare abandonată nu
  mai poate fi terminată (`_Finish` și `_Complete` întorc 5).
- `_Start`: `@ModelKey` zero sau deja folosită (în `TrainingRuns` sau `Models`), `@Seed`
  negativ, `@MaxMissRatePermille` în afara 0–200, orice parametru `NULL` → 2. Cheia deja
  folosită se poate afla doar sub blocarea proiectului, deci acest 2 vine înaintea lui 4 și 6.
- `_Finish`: `@State` este `failed` sau `cancelled` (altceva → 2); `@ErrorCode` este
  obligatoriu la `failed` și interzis (`NULL`) la `cancelled`; forma lui greșită → 2;
  `@DurationMs` este obligatoriu și ≥ 0. `@ErrorCode` este `nvarchar` (coloana rămâne
  `varchar(40)`): într-un parametru `varchar`, SQL Server ar înlocui în tăcere un caracter ca
  `ă` cu `a`, iar un cod greșit ar trece de verificare. Proiect arhivat între timp → 6, iar
  rularea rămâne `running` până la regula de abandonare (un proiect arhivat nu mai primește
  nicio scriere).
- `_Complete`: sume care nu se potrivesc cu `TestDefectCount` / `TestOkCount` ale rulării,
  numere negative, mărimi în afara limitelor, hash-uri `NULL`, raport care nu este JSON sau
  depășește limita, `@EngineVersion` cu altă formă → 2. `@AurocPermyriad` poate fi `NULL`.
  Potrivirea sumelor are nevoie de rulare, deci se verifică sub blocări, după 4 și înaintea
  lui 6 și 5. Proiect arhivat între timp → 6. Rularea devine `succeeded`; modelul primește
  `Version = cea mai mare + 1` și starea `champion` dacă proiectul nu are un champion, altfel
  `challenger` (un challenger existent devine `archived`). `DatasetStamp` al modelului este
  cel al rulării. Ștampila curentă nu se mai compară: imaginile adăugate în timpul antrenării
  nu au făcut parte din ea, iar `DatasetIsCurrent` din listă o spune.
- `_SetChampion`: modelul devine `champion`, fostul champion devine `archived`. Model deja
  champion → 0 fără scriere. Proiect arhivat → 6. Promovarea automată, cu regula ei, este a
  Pasului 8; aici este doar alegerea explicită a unui Admin.
- Orice procedură care arhivează un model aplică regula „cele mai noi 3 arhivate” (cele 3 cu
  versiunea cea mai mare, nu cele arhivate cel mai recent) și întoarce cheile modelelor
  șterse. `_SetChampion` întoarce al doilea set de rezultate la orice 0, gol când nu a scris. Rularea unui model șters rămâne (fără model) până la regula celor 50.
- `_List`, `_Models_List` și `_Models_Get` merg și pe un proiect arhivat. `DatasetIsCurrent`
  se calculează cu o singură ștampilă curentă, sub blocarea proiectului (ca la evaluări).
- Fiecare procedură care scrie verifică din nou, sub blocările ei, că apelantul mai este un
  Admin activ cu sesiune validă.

**Ce garantează baza și ce nu.** Garantează că doar un Admin poate porni și înregistra o
antrenare, că o antrenare nu pornește fără o evaluare actuală care nu este roșie, că
avertismentul unei porniri pe galben rămâne scris, că numerele de pe setul de test ale unui
model se potrivesc cu mărimea setului de test numărată de ea însăși la pornire și că un
proiect are un singur champion. Nu poate verifica faptul că predicțiile au fost făcute cinstit:
ele vin de la serverul ML prin clientul unui Admin.

## Partea C#

| Tip | Rol |
|---|---|
| `ITrainingRepository` (`Licenta.Core/Data`) | Câte o metodă pentru fiecare procedură de mai sus |
| `TrainingReport` și `TrainingReportJson` (`Licenta.Core/Training`) | Rezultatul jobului, citit strict: orice număr în afara limitelor respinge raportul |
| `TrainingMetrics` | Acuratețea, ratele și intervalele lor **recalculate în aplicație din cele patru numere** ale matricei de confuzie (Clopper–Pearson, 95%); valorile venite de la server sunt doar comparate cu ele. `TargetSupported`: limita de jos a acurateței ≥ ținta proiectului |
| `ITrainingService` / `TrainingService` | Antrenarea cap-coadă și listele (mai jos) |
| `TrainingViewModel` | Pagina Training |

Drumul din `TrainingService.TrainAsync`:

1. Citește ștampila, datasetul și tipurile de defecte, apoi ștampila din nou (ca la evaluare;
   dacă diferă, citește din nou, de cel mult 3 ori).
2. Generează `ModelKey` și apelează `usp_TrainingRuns_Start`. La 5: poarta este închisă,
   pagina arată starea (`TrainingReadiness`). Numerele întoarse de bază trebuie să fie egale
   cu cele ale datasetului citit; altfel rularea este închisă ca `failed`.
3. Șterge folderele rulărilor abandonate întoarse de `_Start`.
4. Pornește jobul `training` și îl urmărește (progres, anulare).
5. La succes: citește raportul strict, verifică potrivirea cu datasetul trimis (numărul de
   imagini de test), **recalculează SHA-256 și mărimea celor patru fișiere de pe disc** și le
   compară cu raportul, apoi apelează `usp_TrainingRuns_Complete`. Token-ul de sesiune se
   citește din nou din `SessionContext` chiar înaintea fiecărui apel către bază: o deblocare
   a ecranului în timpul antrenării îl înlocuiește.
6. La eșec, anulare sau raport respins: `usp_TrainingRuns_Finish` și ștergerea folderului de
   ieșire. Apelul `_Finish` / `_Complete` nu se anulează odată cu jobul.
7. Șterge folderele modelelor întoarse ca șterse.

Blocarea ecranului nu oprește antrenarea. Deconectarea și închiderea ferestrei o anulează;
rularea rămâne `running` în bază și este arătată ca „întreruptă” până la următoarea pornire,
care o trece în `abandoned`.
