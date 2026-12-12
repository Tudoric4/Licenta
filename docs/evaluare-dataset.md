# Evaluarea datasetului — proiectare și contract

Document de referință pentru Pasul 5. Partea Python (`ml/licenta_ml/dataset_quality`,
`ml/licenta_ml/models`), partea SQL (`db/migrations/004_dataset_evaluation.sql`) și partea C#
(`Licenta.Core/Evaluation`, `Licenta.Core/Data`) se scriu după acest contract. Dacă una dintre
ele trebuie să devieze, se corectează întâi documentul. Forma exactă a cererii și a răspunsului
jobului este în `docs/api.md`, „Tipul `dataset_evaluation`”.

## Ce face și cine face ce

Înainte de antrenare, aplicația spune dacă pozele sunt destule și bine făcute și ce lipsește.

1. Aplicația (un Admin) cere bazei **ștampila** datasetului, citește tipurile de defecte și
   lista imaginilor, apoi cere din nou ștampila. Dacă cele două diferă, datasetul s-a schimbat
   în timpul citirii și citirea se repetă (cel mult de 3 ori).
2. Aplicația pornește pe serverul ML jobul `dataset_evaluation`, cu lista imaginilor (căi
   relative la rădăcina de date, construite din chei) și pragurile proiectului.
3. Serverul citește copiile de lucru și măștile, face verificările și întoarce **raportul**:
   scor, verdict, constatări (coduri și numere, niciodată text), imaginile cu probleme.
4. Aplicația validează raportul și îl salvează în bază împreună cu ștampila de la pasul 1.
   Baza îl refuză dacă datasetul s-a schimbat între timp.
5. Textele constatărilor și recomandările se compun în aplicație, din resurse (engleză /
   română), pe baza codurilor și a numerelor.

Serverul ML nu se conectează la baza de date și nu primește nume de fișiere sau de proiecte:
doar chei, etichete și numere.

## Praguri per proiect

Trei valori noi în `dbo.Projects`, cu valorile implicite din plan, modificabile din pagina
Projects (și după ce proiectul are imagini):

| Coloană | Implicit | Permis | Înțeles |
|---|---|---|---|
| `MinOkImages` | 100 | 10–100000 | Câte poze OK trebuie să aibă proiectul |
| `MinImagesPerDefectType` | 30 | 5–100000 | Câte poze trebuie să conțină fiecare tip de defect activ |
| `TargetAccuracyPermille` | 990 | 900–999 | Ținta de acuratețe a proiectului, în miimi (990 = 99,0%) |

Din țintă rezultă mărimea necesară a setului de test. Pagina Training spune că ținta este
susținută doar când **limita de jos** a intervalului exact de 95% (Clopper–Pearson, cu două
cozi egale) al acurateței măsurate pe setul de test atinge ținta (`docs/antrenare.md`,
`TrainingMetrics.TargetSupported`). Cu `n` poze de test, toate judecate corect, limita de jos
este `0,025^(1/n)`; mai sus de atât nu poate ajunge niciun rezultat. De aceea:

`min_test_images` = cel mai mic `n` cu `0,025^(1/n) ≥ TargetAccuracyPermille / 1000`

| Țintă | 90% | 95% | 98% | 99% | 99,5% | 99,9% |
|---|---|---|---|---|---|---|
| Poze de test necesare | 36 | 72 | 183 | **368** | 736 | 3688 |

Calculul se face în aplicație, într-un singur loc: `QualityThresholds.MinTestImages` întoarce
`TrainingMetrics.MinTestImagesForTarget`, aceeași funcție din care pagina Training își ia
numărul din mesajul „sunt necesare cel puțin N”. Evaluarea și raportul unui model nu pot
cere deci două mărimi diferite pentru aceeași țintă (un test le compară pentru fiecare țintă
permisă, 900–999).

Până la versiunea aceasta mărimea venea din regula celor trei (`ceil(3000 / (1000 − țintă))`:
300 pentru 99%), o aproximare a limitei cu **o singură** coadă de 5%. Era mai mică decât cere
intervalul cu două cozi afișat de pagina Training (368), deci un proiect putea primi verde la
evaluare și apoi „setul de test este prea mic” la antrenare.

## Verificările

Fiecare constatare are un **cod** stabil, o **grupă**, o **gravitate** (`error`, `warning`,
`info`), un dicționar de **valori** numerice, eventual un `class_index` (tipul de defect) și
lista imaginilor la care se referă (cel mult 200 de id-uri, plus numărul total).

Gravitatea decide verdictul: cel puțin un `error` → **roșu** (antrenarea este blocată); fără
`error`, dar cu cel puțin un `warning` → **galben** (antrenarea este permisă, cu avertisment);
altfel **verde**. `info` nu schimbă verdictul.

Toate măsurătorile pe pixeli se fac pe **copia de lucru** (512×512, ce văd modelele), doar în
dreptunghiul cu conținut (`content`), fără marginile completate cu negru.

### Cantitate (`quantity`)

| Cod | Gravitate | Când | Valori |
|---|---|---|---|
| `too_few_ok_images` | error | Poze OK < `min_ok_images` | `have`, `need`, `missing` |
| `no_defect_types` | error | Niciun tip de defect activ | — |
| `too_few_defect_images` | error | Pentru un tip activ: poze a căror mască îl conține < `min_images_per_defect_type` | `have`, `need`, `missing`; `class_index` |
| `no_ok_in_test` | error | Există poze OK, dar niciuna în test | — |
| `no_defect_in_test` | error | Există poze cu defect, dar niciuna în test | — |
| `defect_type_not_in_test` | warning | Un tip activ are poze, dar niciuna în test | `class_index` |
| `test_set_too_small` | warning | Poze în test < `min_test_images` | `have`, `need`, `missing`, `supported_permille` (cea mai mare țintă, în miimi, pe care o poate susține setul actual dacă nicio poză nu este greșită: cel mai mare `t` cu `0,025^(1/have) ≥ t / 1000`; 0 fără poze de test, cel mult 999) |
| `unannotated_defect_images` | warning | Poze cu eticheta „defect” fără mască | `count`; imagini |
| `defect_type_imbalance` | warning | Cel mai mare număr de poze pe un tip activ > 5 × cel mai mic (ambele > 0) | `largest`, `smallest`, `largest_class_index`, `smallest_class_index` |

„Poze care conțin tipul k” se numără din fișierele măștilor (cel puțin un pixel cu valoarea
k în `content`), nu din bază.

`supported_permille` și `min_test_images` sunt două fețe ale aceleiași comparații:
`supported_permille(n) ≥ țintă` exact când `n ≥ min_test_images(țintă)` (368 de poze → 990;
367 → 989). Exemple: 5 poze → 478, 76 → 952, 300 → 987.

**Rapoartele deja salvate** păstrează numerele cu care au fost calculate (regula celor trei:
`need` 300 pentru 99%, `supported_permille = 1000 − ceil(3000 / have)`). Sunt text stocat, se
citesc și se afișează neschimbate; aplicația nu verifică aceste două numere față de țintă.
Ștampila datasetului nu conține `min_test_images`, deci o evaluare făcută înainte de schimbare
rămâne „actuală” până la prima schimbare a datasetului sau a pragurilor: un proiect cu
300–367 de poze de test (la ținta de 99%) își păstrează până atunci verdictul vechi, fără
constatarea `test_set_too_small`. O evaluare nouă o adaugă.

### Calitate (`quality`)

| Cod | Gravitate | Când | Valori |
|---|---|---|---|
| `unreadable_image` | error | Copia de lucru lipsește, nu este PNG valid sau nu are 512×512 | `count`; imagini |
| `unreadable_mask` | error | Masca lipsește, nu este PNG valid cu un canal de 8 biți sau nu are 512×512 | `count`; imagini |
| `blurry_images` | warning | Varianța Laplacianului mult sub cea obișnuită în proiect (sau aproape zero) | `count`; imagini |
| `underexposed_images` | warning | Luminozitate medie mult sub cea obișnuită în proiect (sau aproape negru) | `count`; imagini |
| `overexposed_images` | warning | Luminozitate medie mult peste cea obișnuită (sau aproape alb) | `count`; imagini |
| `low_resolution` | warning | Zona din original din care s-a făcut copia are latura mare sub 256 px | `count`; imagini |
| `inconsistent_resolution` | info | Poze cu altă mărime a zonei sursă decât cea mai frecventă | `count`, `distinct_sizes`; imagini |
| `near_duplicates` | warning | Poze aproape identice cu o alta din aceeași parte (antrenare / test); se listează copiile, nu prima | `count`; imagini |
| `train_test_leak` | warning | Poze din antrenare aproape identice cu una din test | `count`; imaginile din antrenare |
| `empty_mask` | warning | Mască fără niciun pixel marcat în `content` | `count`; imagini |
| `tiny_mask` | warning | Mască cu mai puțin de 16 pixeli marcați | `count`; imagini |
| `large_mask` | warning | Mască ce acoperă peste 60% din `content` | `count`; imagini |
| `unknown_mask_class` | warning | Mască ce conține o valoare care nu este un tip de defect activ | `count`; imagini |

Pragurile exacte (constante în `dataset_quality/quality.py`):

- **Neclaritate:** Laplacian cu 4 vecini pe imaginea gri; se semnalează o poză cu varianța sub
  `0,3 ×` mediana proiectului (dacă sunt cel puțin 8 poze citite) sau sub `1,0`.
- **Expunere:** luminozitatea medie `m` (0–255). Sub: `m < mediană − max(40, 3,5 × 1,4826 ×
  MAD)` sau `m < 12`. Peste: simetric, sau `m > 243`. Regula relativă cere cel puțin 8 poze.
- **Aproape-duplicate:** amprentă dHash de 64 de biți a conținutului la distanță Hamming ≤ 5
  **și** diferență pătratică medie (RMS) ≤ 2,5 niveluri între miniaturile gri de 32×32. Al
  doilea criteriu deosebește „aceeași poză salvată altfel” de „două piese care arată la fel”.
  Este o măsură pătratică pentru ca toate perechile să poată fi comparate printr-un produs de
  matrice: cu o cameră fixă și piese identice aproape toate pozele au aceeași amprentă, iar
  compararea pereche cu pereche ar dura de zeci de ori mai mult (măsurat: 5000 de poze cu
  aceeași amprentă în 1,6 s; 20000 în 11,5 s). Decizia este exactă, pe numere întregi.
- **Copie** înseamnă orice poză care are un aproape-duplicat cu id mai mic în aceeași parte:
  într-un lanț A ~ B ~ C se listează B și C.
- **Măști:** se numără doar pixelii din `content`. `tiny_mask` înseamnă între 1 și 15 pixeli
  (o mască goală este doar `empty_mask`); `unknown_mask_class` acoperă și tipurile dezactivate.
- `low_resolution` și `inconsistent_resolution` se calculează din parametri, deci acoperă și
  pozele necitibile. La egalitate de frecvență, mărimea „obișnuită” este cea mai mică.
- „Poze OK” la `too_few_ok_images` și în `summary` înseamnă toate intrările cu eticheta `ok`,
  inclusiv cele necitibile (acelea dau oricum `unreadable_image`, deci verdict roșu).
- `defect_type_imbalance` compară doar tipurile active care au cel puțin o poză și cere cel
  puțin două astfel de tipuri.

Limită cunoscută: regulile relative compară pozele între ele. Un proiect în care toate pozele
sunt la fel de neclare sau la fel de întunecate nu este semnalat.

### Diversitate (`diversity`)

Are nevoie de PyTorch și de ponderile backbone-ului. Fiecare poză primește un vector de
trăsături (media globală a ieșirii `layer3` din WideResNet50-2, normalizată); distanța este
`1 − cosinus`.

| Cod | Gravitate | Când | Valori |
|---|---|---|---|
| `low_diversity` | warning | Cel puțin 30% din pozele OK de antrenare au o altă poză OK de antrenare la distanță sub pragul de redundanță | `count`, `share_permille`; imagini |
| `unusual_images` | info | Poze OK foarte departe de toate celelalte poze OK (posibil alt produs sau etichetă greșită) | `count`; imagini |
| `test_differs_from_train` | warning | Pozele OK de test sunt, în mediană, de peste 2 ori mai departe de antrenare decât sunt pozele de antrenare între ele | `ratio_permille` |

Se rulează doar dacă sunt cel puțin 8 poze OK de antrenare (altfel grupa este `skipped`, motiv
`not_enough_data`). Pragurile numerice sunt constante în `dataset_quality/diversity.py`.

Precizări:

- Vectorul unei poze se calculează din dreptunghiul `content` adus la 256×256 (fără marginile
  negre), în aceeași trecere prin rețea ca trăsăturile estimării.
- Pragul de redundanță este `0,0006`. Prinde doar copii aproape exacte (aceeași poză mutată
  cu 1–2 pixeli sau salvată din nou la calitate mare). Media lui `layer3` pe toată poza se
  schimbă foarte puțin când piesa se mișcă, deci copiile recomprimate sau ușor neclare nu pot
  fi deosebite aici de poze cu adevărat diferite; pe acelea le prinde `near_duplicates`.
- `unusual_images` privește pozele OK din ambele părți: distanța până la cea mai apropiată
  altă poză OK peste `max(mediană + 6 × 1,4826 × MAD, 4 × mediană, 0,02)`.
- `test_differs_from_train` cere cel puțin o poză OK de test.
- **Toate aceste praguri sunt calibrate doar pe imagini sintetice** (scene generate, cu
  backbone-ul real). Pe poze reale de producție trebuie reverificate; în special pragul de
  redundanță depinde de zgomotul senzorului.

### Estimare (`estimate`)

Are nevoie de PyTorch și de ponderi. Răspunde la întrebarea „ajung pozele OK?” cu modelul cel
mai ieftin: un PatchCore redus (intrare 256×256, trăsături din `layer2` + `layer3`, proiecție
aleatoare fixă la 128 de dimensiuni, bancă de memorie din cel mult 20 000 de petice alese
aleator, scor = cea mai mare distanță a unui petic față de bancă).

- Datele: **doar partea de antrenare**. Setul fix de test nu este citit de această grupă.
- Validare încrucișată în 4 părți pe pozele OK de antrenare. Pentru fiecare parte și fiecare
  fracție (25, 50, 75, 100%) din restul pozelor OK se construiește banca și se calculează AUROC
  între pozele OK ținute deoparte și pozele cu defect din antrenare.
- **Părțile sunt formate din grupuri întregi de aproape-duplicate** (`images[].group`, adică
  `GroupKey` din bază). Altfel o poză ținută deoparte și-ar găsi copia în bancă, ar primi un
  scor aproape zero și ar umfla AUROC: pe date în care clasele nu se deosebesc deloc, 40 de poze
  în perechi de copii dădeau 0,86 în loc de circa 0,5. Cu mai puțin de 4 grupuri distincte grupa
  este sărită (`not_enough_data`).
- Curba este socotită „în creștere” doar dacă exponentul ajustat este cel puțin 0,05 **și**
  câștigul dintre primul și ultimul punct depășește abaterea dintre părți; o curbă care este
  doar zgomot poate avea panta pozitivă din întâmplare.
- Curba (număr de poze OK → AUROC mediu) se extrapolează cu o lege de putere,
  `1 − AUROC = a × n^(−b)`, până la ținta proiectului (`TargetAccuracyPermille / 1000`).
- Cel mult 600 de poze OK și 300 cu defect (alese determinist); totul are seed fix, deci două
  rulări pe aceleași date dau același rezultat.
- Se rulează doar cu cel puțin 16 poze OK și 4 cu defect în antrenare.
- Punctele curbei au pe axa orizontală numărul de poze din banca de memorie; ultimul punct
  folosește circa trei sferturi din pozele OK de antrenare, pentru că un sfert este ținut
  deoparte. `ok_train_needed` este exprimat ca „poze OK de antrenare, când toate construiesc
  banca”, deci poate ieși mai mic decât `ok_train_have`: atunci pozele existente sunt, după
  estimare, la limită suficiente, iar aplicația spune asta în loc să ceară un număr de poze.
- `value` și `spread` sunt rotunjite la 4 zecimale; `current_permille` este partea întreagă
  a lui `AUROC × 1000`.

| Cod | Gravitate | Când | Valori |
|---|---|---|---|
| `estimate_below_target` | warning | AUROC la 100% din date < țintă | `current_permille`, `target_permille`, `trend` (0 = plat, 1 = crește), `ok_train_have` (pozele OK de antrenare ale proiectului), `ok_train_needed` (câte ar fi necesare, pe aceeași scară; lipsește dacă nu se poate estima sau depășește de 20 de ori numărul actual) |
| `weak_separation` | warning | AUROC la 100% < 0,70: defectele abia se deosebesc de pozele OK | `current_permille` |

Limite cunoscute ale estimării, de verificat pe date reale: banca are cel mult 20 000 de
petice, adică tot ce dau circa 20 de poze; peste acest număr, mai multe poze înseamnă o
alegere aleatoare dintr-o mulțime mai variată, nu o bancă mai mare, deci curba poate ieși mai
plată decât ar fi cu un PatchCore complet. Două copii ale aceleiași poze ajunse în grupuri
diferite (un grup are cel mult 8 imagini) pot sta în părți diferite.

**Ce este și ce nu este acest număr.** Este o estimare a separabilității, făcută cu un model
simplificat, pe pozele de antrenare. Nu este acuratețea modelului final și nu se afișează ca
acuratețe: aceea se măsoară doar pe setul fix de test, la Pasul 6.

### Grupe sărite

O grupă care nu poate rula are `status: "skipped"` și un motiv: `torch_unavailable`,
`backbone_unavailable` (fișierul de ponderi lipsește sau are alt SHA-256), `not_enough_data`.
Motivul este al fiecărei grupe: una fără date destule spune `not_enough_data` chiar dacă
lipsește și PyTorch. Dacă niciuna nu are date destule, PyTorch nu este încărcat deloc.
Pentru primele două se adaugă constatarea `ml_environment_incomplete` (grupa `environment`,
`warning`), ca verdictul să nu fie verde fără ca toate verificările să fi rulat.

## Scorul

Fiecare grupă care a rulat are un scor 0–100:

- **Cantitate:** media simplă a rapoartelor `min(1, have / need)` pentru: poze OK, fiecare tip
  de defect activ (câte un termen), setul de test. Fără tipuri active, în locul lor intră un
  singur termen 0.
- **Calitate:** `100 × (1 − p)`, unde `p` este ponderea pozelor cu cel puțin o problemă de
  calitate de gravitate `warning` sau `error`.
- **Diversitate:** `100 × (1 − ponderea pozelor redundante)`, înjumătățit dacă
  `test_differs_from_train`.
- **Estimare:** AUROC la 100% din date, dus liniar din `[0,5; țintă]` în `[0; 100]`.

Scorul total este media ponderată a grupelor care au rulat (cantitate 40, calitate 25,
diversitate 15, estimare 20; ponderile grupelor sărite se redistribuie), rotunjită, apoi
limitată de verdict: cel mult 49 la roșu, cel mult 89 la galben. Rotunjirea este „jumătatea
în sus”. Calitatea unui proiect fără imagini este 100; scorul total fără nicio grupă rulată
este 0.

## Baza de date (migrarea 004)

Regulile comune din `docs/dataset.md` rămân valabile: schema `app`, `@SessionToken
binary(32)` ca prim parametru, sesiune de **Admin** verificată în bază, primul set de
rezultate cu `Status tinyint` (aceleași valori 0–6), fără SQL dinamic, parametrii copiați în
variabile locale în primele instrucțiuni, nicio procedură într-o tranzacție a apelantului.

### Tabele

`dbo.Projects` primește `MinOkImages int NOT NULL` (implicit 100), `MinImagesPerDefectType int
NOT NULL` (implicit 30), `TargetAccuracyPermille smallint NOT NULL` (implicit 990), cu
constrângerile din tabelul de mai sus.

`dbo.DatasetEvaluations`:

| Coloană | Tip | Conținut |
|---|---|---|
| `EvaluationId` | bigint IDENTITY (PK) | |
| `ProjectId` | int (FK `Projects`) | index pe (`ProjectId`, `EvaluationId` DESC) |
| `DatasetStamp` | binary(32) | Starea datasetului pe care o descrie evaluarea |
| `Score` | tinyint 0–100 | |
| `Verdict` | varchar(6) | `red`, `yellow`, `green` (colaționare binară) |
| `ErrorCount`, `WarningCount` | int ≥ 0 | Numărul constatărilor de fiecare gravitate |
| `ImageCount`, `OkCount`, `DefectCount`, `TestCount` | int ≥ 0 | **Numărate de bază** la salvare, nu primite de la client |
| `DurationMs` | int ≥ 0 | Cât a durat jobul |
| `EngineVersion` | varchar(20) | Versiunea `licenta_ml`: 1–20 caractere dintre cifre, litere ASCII și `. + _ -` |
| `Report` | nvarchar(max) | Raportul JSON; `ISJSON(Report) = 1`, cel mult 262144 de unități UTF-16 (`DATALENGTH ≤ 524288`, aceeași unitate ca `string.Length` din .NET) |
| `CreatedByUserId` | int (FK `Users`) | |
| `CreatedAt` | datetime2(3) | |

Constrângeri: `Verdict = 'red'` exact când `ErrorCount > 0`; `Verdict = 'yellow'` exact când
`ErrorCount = 0` și `WarningCount > 0`; `Score ≤ 49` la roșu și `≤ 89` la galben;
`OkCount + DefectCount = ImageCount` și `TestCount ≤ ImageCount`.

Se păstrează cele mai noi 50 de evaluări ale fiecărui proiect; `usp_DatasetEvaluations_Save`
le șterge pe cele mai vechi.

### Ștampila datasetului

`internal.ufn_DatasetStamp(@ProjectId)` întoarce `binary(32)`: SHA-256 peste o descriere
canonică a tot ce poate schimba rezultatul unei evaluări — cele trei praguri, `TestPercent`,
zona de interes, tipurile de defecte (`ClassIndex`, `IsActive`) și, pentru fiecare imagine în
ordinea `ImageId`: `ImageId`, `Label`, `Split`, `MaskKey`. Numele nu intră în ștampilă.
Pentru client ștampila este opacă: o primește și o trimite înapoi neschimbată.

Textul canonic (ASCII; GUID-ul cu majuscule și cratime; fiecare listă este precedată de
lungimea ei, deci două stări diferite nu pot da același text):

```
licenta-dataset-stamp-v1|P{ProjectId}|K{MinOk},{MinPerType},{Target}|S{TestPercent}|R{none | x,y,w,h}|T{n}:{ClassIndex:0/1,...}|I{n}:{ImageId,label,split,MASKKEY sau -;...}|end
```

`ProjectId` face parte din text, deci două proiecte nu au niciodată aceeași ștampilă.

O evaluare este **actuală** cât timp ștampila ei este egală cu ștampila curentă a proiectului.
Orice import, ștergere, schimbare de etichetă, mască salvată, tip de defect activat sau
dezactivat ori prag schimbat o face **depășită**.

### Proceduri

| Procedură | Parametri | Rezultat | 5 = Conflict înseamnă |
|---|---|---|---|
| `usp_Projects_SetThresholds` | `@ProjectId int, @MinOkImages int, @MinImagesPerDefectType int, @TargetAccuracyPermille smallint` | `Status` (aceleași valori → 0 fără scriere; 6 la proiect arhivat) | — |
| `usp_DatasetEvaluations_GetStamp` | `@ProjectId int` | `Status, DatasetStamp` | — |
| `usp_DatasetEvaluations_Save` | `@ProjectId int, @DatasetStamp binary(32), @Score tinyint, @Verdict varchar(7), @ErrorCount int, @WarningCount int, @DurationMs int, @EngineVersion varchar(21), @Report nvarchar(max)` | `Status, EvaluationId` | Ștampila primită diferă de cea curentă (datasetul s-a schimbat în timpul evaluării), **sau** verdictul nu este `red` deși baza vede ea însăși că datele nu ajung (lista de mai jos) |
| `usp_DatasetEvaluations_List` | `@ProjectId int` | `Status`; apoi cel mult 50 de rânduri, cele mai noi întâi: `EvaluationId, CreatedAt, CreatedBy` (numele contului), `Score, Verdict, ErrorCount, WarningCount, ImageCount, OkCount, DefectCount, TestCount, DurationMs, IsCurrent bit` | — |
| `usp_DatasetEvaluations_Get` | `@EvaluationId bigint` | `Status`; apoi un rând cu aceleași coloane plus `ProjectId, EngineVersion, Report` | — |

Precizări:

- `usp_Projects_List` (din 003) este recreată în 004 și întoarce, după coloanele existente,
  `MinOkImages, MinImagesPerDefectType, TargetAccuracyPermille`.
- `usp_DatasetEvaluations_Save`: parametru `NULL`, verdict necunoscut, numere negative, scor
  peste limita verdictului, verdict nepotrivit cu numărul de erori / avertismente, raport care
  nu este JSON sau depășește limita → 2. Proiect arhivat → 6. Ordinea: 1, 2, 4, 6, 5.
  Ștampila curentă se calculează și se compară sub blocarea de actualizare a rândului din
  `Projects`, aceeași blocare pe care o iau procedurile care schimbă datasetul; astfel nicio
  schimbare nu se poate strecura între comparație și scriere.
- `usp_DatasetEvaluations_List` și `_Get` merg și pe un proiect arhivat.
- Listarea calculează ștampila curentă o singură dată, nu pentru fiecare rând.
- `_GetStamp`, `_List` și `_Get` iau și ele blocarea de actualizare a rândului din `Projects`
  cât calculează ștampila, ca ea să descrie o singură stare scrisă complet. Prețul: așteaptă
  puțin în spatele unei schimbări în curs a aceluiași proiect (de exemplu un import).
- `_Save` refuză (5) un verdict `yellow` sau `green` când baza vede ea însăși, sub blocarea
  proiectului, oricare dintre: mai puține poze OK decât `MinOkImages` (toate pozele OK, din
  antrenare și din test); niciun tip de defect activ; mai puține imagini cu mască decât
  `MinImagesPerDefectType` (fiecare tip activ cere atâtea poze marcate, deci mai puține în
  total nu pot ajunge niciodată); poze OK, dar niciuna în test; poze cu defect, dar niciuna
  în test. Fiecare dintre ele este o eroare a contractului, deci singurul verdict consecvent
  este roșu. Sunt condiții necesare, nu suficiente: de exemplu baza nu știe câte poze are
  fiecare tip de defect, pentru că asta se vede doar în măști.
- `_Get` citește rândul o singură dată: dacă evaluarea tocmai a fost ștearsă de regula celor
  50, răspunsul este 4, niciodată 0 urmat de un rând lipsă.
- Clientul trimite un scor din afara intervalului 0–255 ca 255 și o țintă din afara lui
  `smallint` ca valoare invalidă, ca ele să fie refuzate (2), nu aduse la o valoare validă.

Limită cunoscută a citirii între două ștampile: o schimbare făcută și anulată de alt Admin
exact între cele două citiri (o etichetă schimbată și pusă la loc, un tip dezactivat și
reactivat) nu este văzută, iar o pagină citită între timp poate conține starea intermediară.
Cere doi administratori care lucrează pe același proiect în aceleași secunde.

**Ce garantează baza și ce nu.** Garantează că doar un Admin poate înregistra o evaluare, că
o evaluare este legată de o stare a datasetului care exista în momentul salvării, că verdictul
este consecvent cu numărul de constatări și că un verdict care permite antrenarea nu poate fi
înregistrat cât timp lipsește ceva ce poate număra ea (lista de la `_Save`). Nu poate verifica restul
raportului: acela vine de la serverul ML prin clientul unui Admin.

## Poarta antrenării

Starea se deduce din cea mai nouă evaluare a proiectului (`TrainingReadiness`, în C#):

| Stare | Când | Efect |
|---|---|---|
| `NotEvaluated` | Nicio evaluare | Antrenarea blocată |
| `Outdated` | Cea mai nouă evaluare nu mai este actuală | Blocată, până la o evaluare nouă |
| `Blocked` | Actuală, verdict roșu | Blocată |
| `AllowedWithWarnings` | Actuală, galben | Permisă; avertismentul se înregistrează la pornirea antrenării |
| `Ready` | Actuală, verde | Permisă |

La Pasul 5 starea este afișată în pagina Dataset. Pagina Training și procedura care pornește
o antrenare apar la Pasul 6; aceea va verifica poarta **în bază** (ștampilă + verdict), nu doar
în aplicație.

## Partea C#

| Tip | Rol |
|---|---|
| `QualityThresholds` | Cele trei praguri și `MinTestImages`; regulile de validare în `DatasetRules` |
| `IDatasetEvaluationService` / `DatasetEvaluationService` | Rulează o evaluare cap-coadă (ștampilă, citire, job, validare, salvare), listează istoricul, citește un raport, schimbă pragurile |
| `EvaluationReport`, `EvaluationFinding`, … | Raportul, validat la primire: coduri necunoscute sunt păstrate și afișate generic; numere în afara limitelor resping raportul |
| `IEvaluationRepository` | Câte o metodă pentru fiecare procedură de mai sus |
| `EvaluationViewModel` | Fila „Evaluation” din pagina Dataset: pornire, progres, anulare, raport, istoric, filtrarea listei după imaginile unei constatări |
