# Feedback și re-antrenare (Pasul 8) — proiectare și contract

Document de referință pentru Pasul 8. Migrarea `db/migrations/009_feedback_retraining.sql`,
jobul `model_evaluation` al serverului ML și codul din `Licenta.Core/Feedback` și
`Licenta.Core/Retraining` se scriu după el. Dacă una dintre părți trebuie să devieze, se
corectează întâi documentul.

Retragerea unui feedback dat din greșeală (migrarea `db/migrations/011_feedback_undo.sql`,
schema 11) este descrisă în secțiunile „Decizii”, „Baza de date (migrarea 011)” și „Aplicația”.

## Ce face

1. În pagina Inspection, pentru fiecare rezultat **înregistrat**, utilizatorul (Operator sau
   Admin) spune adevărul: **OK** sau **NOK**. La NOK poate marca defectul cu un Brush rapid,
   pornind de la harta prezisă de model. Asta este un *feedback*.
2. Poza confirmată este copiată în datasetul proiectului, **doar în partea de antrenare**.
3. Când numărul de poze confirmate și încă nefolosite ajunge la pragul proiectului (N, implicit
   50), re-antrenarea este *datorată*. Ea pornește singură când placa video este liberă (nicio
   inspecție și nicio antrenare în aplicație) și un Admin este autentificat, sau oricând la
   cererea unui Admin.
4. Re-antrenarea: evaluarea datasetului (dacă cea păstrată nu mai este actuală) → antrenarea
   unui model nou (Challenger) → măsurarea Champion-ului pe **același set fix de test, cel de
   acum** → regula de promovare, aplicată de baza de date.
5. Rezultatul (promovat sau nu, cu numerele ambelor modele) rămâne scris în bază.

## Decizii

- **Re-antrenarea rulează doar într-o sesiune de Admin.** Înregistrarea unui model și schimbarea
  Champion-ului sunt operații de Admin, verificate de bază (Pasul 6); un Operator nu le poate
  face nici indirect. Cu un Operator autentificat, re-antrenarea datorată așteaptă.
- **Feedback-ul este o singură dată pe inspecție și nu se modifică**, dar poate fi **retras**
  („Undo”, migrarea 011) cât timp poza lui nu a fost folosită; după retragere inspecția poate
  primi din nou un feedback. Regulile retragerii, toate hotărâte de bază din token-ul sesiunii:
  - **Retragerea numește feedback-ul, nu inspecția.** Apelul poartă `FeedbackId` (cel arătat pe
    card) împreună cu `InspectionId`, iar baza șterge doar rândul care le are pe amândouă. O
    inspecție poate avea pe rând mai multe feedback-uri (dat, retras, dat din nou); un apel doar
    cu inspecția ar șterge feedback-ul pe care îl are ea *acum*: o retragere al cărei răspuns
    s-a pierdut și care este trimisă din nou ar lua, cu poza lui, feedback-ul dat între timp de
    altcineva. `FeedbackId` este o identitate și nu se refolosește, deci un apel poate șterge
    doar feedback-ul care i-a fost arătat apelantului. Pagina primește id-ul de la bază:
    `usp_Feedback_Add` îl întoarce la 0 și, din 011, și la 3 („inspecția are deja un feedback”).
  - **Cine:** utilizatorul care a dat feedback-ul sau orice Admin activ. Altcineva primește
    starea 8: află doar că feedback-ul numit există și nu este al lui. Nu este o informație
    nouă: că o inspecție are un feedback, și id-ul lui, află orice utilizator activ din starea 3
    a lui `usp_Feedback_Add` (așa se impune „un singur feedback pe inspecție”); listele
    (`usp_Inspections_List`) nu o arată. Nu află cine l-a dat, ce s-a confirmat și ce s-a
    întâmplat cu poza, iar numirea unui feedback nu dă niciun drept asupra lui.
  - **Până când** (pentru un feedback a cărui poză este în dataset): cât timp **niciun model
    nu a putut învăța din poză** și nimic nu o poate citi chiar atunci.
    - Starea 5, definitiv: poza **a fost luată de o re-antrenare** (`RetrainingId` nenul)
      **sau proiectul are o antrenare `succeeded` pornită în clipa feedback-ului ori după ea**
      (`TrainingRuns.StartedAt >= FeedbackItems.CreatedAt`). A doua regulă acoperă antrenările
      obișnuite și re-antrenările începute înaintea feedback-ului, care antrenează pe toate
      pozele de antrenare fără să scrie `RetrainingId`. Modelul a învățat din poză, iar
      corectura (eticheta, masca sau ștergerea pozei) o face un Admin în pagina Dataset, ca la
      orice poză.
    - De ce această direcție a comparației: o rulare antrenează pe datasetul citit de
      aplicație înaintea lui `usp_TrainingRuns_Start`, iar pornirea este refuzată dacă ștampila
      datasetului nu mai este cea citită (010). O poză este în acel dataset doar dacă
      `usp_Feedback_Add` al ei s-a încheiat înaintea citirii, deci `CreatedAt` al feedback-ului
      (luat la începutul acelui apel) este înaintea lui `StartedAt` (luat la începutul
      pornirii, după citire). Invers regula greșește doar în direcția sigură: un feedback
      început chiar înaintea unei porniri și încheiat chiar după ea, sau unul dat la aceeași
      citire a ceasului ca pornirea (ceasul serverului poate sta pe loc câteva milisecunde),
      este refuzat deși rularea nu i-a citit poza.
    - Starea 7, deocamdată (se încearcă din nou mai târziu): proiectul are o re-antrenare
      `running`, o antrenare vie (lease reînnoit în ultimele 60 s) sau **o antrenare încă
      `running` pornită în clipa feedback-ului ori după ea, chiar cu lease-ul expirat**:
      `usp_TrainingRuns_Complete` înregistrează modelul unei rulări `running` oricât de vechi
      i-ar fi lease-ul, deci o aplicație care a pierdut baza un timp mai poate face din ea un
      model care a învățat din poză.
    - **Ce este garantat:** nu se șterge nicio poză din care a învățat un model aflat în
      evidență: nici una luată de o re-antrenare, nici una aflată în dataset la pornirea unei
      rulări care a reușit sau mai poate reuși. „În evidență” înseamnă rulările pe care
      `dbo.TrainingRuns` le mai are: cele mai noi 50 ale proiectului și orice rulare al cărei
      model există (005), deci orice Champion, Challenger și model arhivat. **Ce nu este
      acoperit:** o rulare ștearsă de acea regulă de păstrare (nici modelul ei nu mai există)
      și un ceas al serverului dat înapoi între cele două apeluri.
  - **Ce șterge:** rândul feedback-ului și, dacă feedback-ul a adăugat o poză care mai este în
    dataset, **exact acea poză** împreună cu adnotarea ei. Un feedback care nu a adăugat nimic
    (`Outcome` 2 sau 3) ori a cărui poză a fost deja ștearsă de un Admin se retrage doar ca
    rând: nu este nimic de scos din dataset, deci nici re-antrenarea în curs nu contează.
  - **Setul de test nu poate fi atins.** Poza ștearsă este cea din `FeedbackItems.ImageId`,
    coloană scrisă doar de `usp_Feedback_Add` cu poza creată de același apel; în plus
    retragerea o șterge numai dacă rândul ei este al aceluiași proiect, are
    `Source = 'feedback'` și `Split = 'train'` și a fost creat de același utilizator în aceeași
    clipă ca feedback-ul. Orice altceva (o poză de test, una importată, una a altui feedback)
    primește starea 5 și nu se scrie nimic.
  - **Urma rămâne:** cine a retras ce și când se scrie în `dbo.FeedbackUndos` (cele mai noi
    1 000 pe proiect), împreună cu cheile fișierelor pozei scoase, și în logul aplicației.
  - **O retragere trimisă din nou este același succes.** Dacă feedback-ul numit nu mai există
    și `dbo.FeedbackUndos` are rândul retragerii lui, apelul primește 0 cu aceleași chei de
    fișiere, când apelantul este cel care l-a retras sau un Admin. **Nu se scrie nimic** (niciun
    al doilea rând de urmă, nicio altă schimbare). Așa poate aplicația al cărei prim răspuns s-a
    pierdut să șteargă fișierele pozei scoase. Cheile sunt întoarse doar cât timp niciun rând din
    `Images` nu are acel `FileKey` și nicio adnotare acel `MaskKey` (nu se poate întâmpla decât
    dacă un client refolosește intenționat o cheie): un fișier la care se referă un rând nu
    este niciodată numit pentru ștergere. Oricine altcineva, ca și un feedback al cărui rând de
    urmă a ieșit din cele 1 000, primește 4.
  - Poza scoasă schimbă ștampila datasetului, deci evaluarea păstrată devine neactuală (ca la
    orice ștergere), iar coada re-antrenării scade cu unu. Pornirea automată citește coada din
    bază și `usp_Retraining_Begin` verifică din nou pragul sub blocarea proiectului, deci o
    coadă coborâtă sub prag nu mai pornește nimic.
  - Limită cunoscută: o re-antrenare rămasă `running` după o aplicație închisă forțat blochează
    retragerea pozelor (starea 7) până la următoarea pornire a unei re-antrenări, care o închide
    ca `abandoned`. La fel, o antrenare rămasă `running` blochează retragerea pozelor date
    înaintea pornirii ei până când următoarea pornire a unei antrenări pe proiect o trece în
    `abandoned`. Un Admin poate șterge poza din pagina Dataset și în acest timp.
- **O poză din feedback nu ajunge în test și nici lângă test.** Baza scrie ea `Split = 'train'`
  (constrângerea `Source <> 'feedback' OR Split = 'train'` există din 003) și **refuză să
  adauge** o poză a cărei amprentă perceptuală este la cel mult 5 biți de o poză de test a
  proiectului (aceeași poză, inspectată din nou): feedback-ul este înregistrat, poza nu intră
  în dataset.
- **„Scorul general” este numărul de poze de test clasificate corect** (acuratețea, pe același
  set). Regula: Challenger-ul este promovat dacă **nu ratează mai multe defecte** decât
  Champion-ul (`FN` mai mic sau egal) **și are strict mai multe poze corecte** (`TP + TN`). La
  egalitate rămâne Champion-ul; un Admin poate promova manual („Make champion”).
- **Champion-ul este măsurat din nou la fiecare re-antrenare**, pe setul de test de acum, cu
  jobul `model_evaluation`. Numerele lui de la antrenare pot fi de pe un set de test mai mic
  (setul de test crește doar când un Admin importă poze). Baza verifică identitatea setului de
  test între pornire și decizie (`internal.ufn_TestSetStamp`).
- **Promovarea este o singură tranzacție în bază.** Fișierele unui model stau în folderul lui
  și nu se mută: „înlocuirea atomică” este schimbarea stării celor două rânduri din `Models`.
  Orice întrerupere înaintea tranzacției lasă Champion-ul neatins și Challenger-ul ca
  Challenger. Inspecția vede Champion-ul nou fără repornire (Pasul 7, starea `NotChampion`).
- **Champion-ul vechi devine `archived`** și poate fi readus de un Admin cu „Make champion”
  (`usp_Models_SetChampion`, din 005; se păstrează cele mai noi 3 arhivate).
- **Pozele confirmate sunt „folosite” la pornirea unei re-antrenări**, reușită sau nu. O
  re-antrenare eșuată nu repornește singură la nesfârșit; pornește din nou după alte N poze
  sau la cererea unui Admin.
- O re-antrenare folosește seed-ul și regula pragului ale antrenării Champion-ului (ca cele
  două modele să fie comparabile); baza le întoarce la pornire. Regula pragului este fie cea
  automată (rulare fără rată de defecte ratate, de la migrarea 010; `docs/antrenare.md`), fie
  limita de ratări cu rata acelei rulări.

## Fișiere pe disc

Feedback-ul copiază copia de lucru a inspecției (`projects/<proiect>/inspections/<cheie>.png`,
512×512) în dataset, sub o cheie nouă `FileKey`:

| Fișier | Conținut |
|---|---|
| `projects/<proiect>/original/<FileKey>.png` | Aceeași copie de lucru (o poză din feedback nu are alt original) |
| `projects/<proiect>/work/<FileKey>.png` | Copia de lucru |
| `projects/<proiect>/masks/<MaskKey>.png` | Masca, doar la NOK cu defectul marcat (un canal, valoare = `ClassIndex`) |

Ordinea este cea din `docs/dataset.md`: fișierele întâi, apoi rândul; dacă rândul nu este scris
sau poza nu este adăugată (`Outcome` 2 sau 3), aplicația șterge fișierele scrise.

La retragere ordinea este inversă, ca la ștergerea unei poze din Dataset: **întâi rândul, apoi
fișierele**. Aplicația șterge fișierele pozei doar după ce baza a răspuns 0, cu cheile întoarse
de bază (`StorageKey`, `FileKey`, `Format`, `MaskKey`), nu cu cele ținute de ea. Un fișier care
nu a putut fi șters doar ocupă loc: niciun cod nu citește folderele ca să găsească poze, un
feedback nou scrie mereu sub o cheie nouă aleatoare (`WriteNewAsync` nu suprascrie), iar baza
refuză o cheie `FileKey` deja folosită, deci un fișier rămas nu poate ajunge din nou poză a
datasetului.

## Baza de date (migrarea 009)

`SchemaInfo.ExpectedVersion` devine 9. Regulile comune sunt cele din `docs/dataset.md` și
`docs/antrenare.md`: schema `app`, `@SessionToken binary(32)` primul parametru, transformat în
hash în primele instrucțiuni, nicio procedură într-o tranzacție a apelantului, fără SQL
dinamic, parametrii text cu un caracter mai lungi decât coloana, rândul proiectului blocat
(`UPDLOCK, HOLDLOCK`) înaintea oricărui alt rând, `FORCESEEK` la căutările după `ProjectId` din
tranzacții, sesiunea verificată din nou sub blocări în procedurile care scriu.

Fiecare procedură întoarce întâi un rând cu `Status tinyint`:

| Status | Nume | Înțeles |
|---|---|---|
| 0 | Done | |
| 1 | Unauthorized | Fără sesiune validă cu rolul cerut |
| 2 | InvalidInput | Un parametru încalcă regulile |
| 3 | Duplicate | Inspecția are deja un feedback (din 011 răspunsul îi poartă `FeedbackId`) |
| 4 | NotFound | Inspecția, proiectul, re-antrenarea sau modelul nu există |
| 5 | Conflict | Vezi fiecare procedură |
| 6 | Archived | Proiectul este arhivat |
| 7 | InUse | Proiectul are o antrenare vie (lease reînnoit în ultimele 60 s); la `usp_Feedback_Undo` și o re-antrenare `running` sau o antrenare `running` pornită de la feedback încoace |
| 8 | NotOwner | Doar `usp_Feedback_Undo` (migrarea 011): feedback-ul este al altui utilizator, iar sesiunea nu este de Admin |

Ordinea verificărilor: 1, 2, 4, 6, 3, 5, 7. La `usp_Feedback_Undo`: 1, 2, 4 (sau 0, pentru
repetarea unei retrageri deja făcute), 8, 6, 5, 7.

### Tabele

`dbo.Projects.RetrainThreshold` — `int NOT NULL`, implicit 50, între 0 și 10000. 0 = nicio
re-antrenare automată. Nu face parte din ștampila datasetului.

`dbo.FeedbackItems`:

| Coloană | Tip | Reguli |
|---|---|---|
| `FeedbackId` | bigint IDENTITY (PK) | |
| `ProjectId` | int (FK `Projects`) | index pe (`ProjectId`, `FeedbackId` DESC) |
| `InspectionId` | bigint, unic | Fără cheie externă: inspecțiile vechi sunt șterse de regula celor 10 000 |
| `Label` | varchar(6) | `ok` sau `defect` (colaționare binară): adevărul spus de utilizator |
| `PredictedDefect` | bit | Verdictul modelului, **copiat de bază** din `Inspections` |
| `ModelVersion` | int | Copiat de bază din `Inspections` |
| `Outcome` | tinyint | 1 = poza a intrat în antrenare; 2 = neadăugată, proiectul are deja o poză cu același conținut; 3 = neadăugată, este aproape identică cu o poză de test |
| `ImageId` | bigint NULL | Poza creată în `Images` (FK cu `ON DELETE SET NULL`); nenul la scriere exact când `Outcome = 1` |
| `RetrainingId` | bigint NULL | Re-antrenarea care a folosit-o; `NULL` = în așteptare |
| `UserId` | int (FK `Users`) | Utilizatorul sesiunii, pus de bază |
| `CreatedAt` | datetime2(3) | Pus de bază (UTC) |

Un feedback **în așteptare** are `Outcome = 1`, `ImageId` nenul și `RetrainingId` `NULL`. Se
păstrează cele mai noi 10 000 de rânduri pe proiect (cele mai vechi sunt șterse de `_Add`).

`dbo.Retrainings`:

| Coloană | Tip | Reguli |
|---|---|---|
| `RetrainingId` | bigint IDENTITY (PK) | |
| `ProjectId` | int (FK `Projects`) | index pe (`ProjectId`, `RetrainingId` DESC) |
| `State` | varchar(9) | `running`, `done`, `failed`, `cancelled`, `abandoned`; cel mult una `running` pe proiect (index unic filtrat) |
| `Trigger` | tinyint | 1 = automat (pragul), 2 = cerut de un Admin |
| `FeedbackCount` | int ≥ 0 | Câte poze în așteptare a luat la pornire |
| `TestStamp` | binary(32) | `internal.ufn_TestSetStamp` la pornire |
| `ChampionModelId`, `ChampionVersion` | bigint, int | Champion-ul de la pornire (fără cheie externă: modelul poate fi șters mai târziu) |
| `ChallengerModelId`, `ChallengerVersion` | bigint NULL, int NULL | Setate la `done` |
| `TestOkCount`, `TestDefectCount` | int NULL | La `done`: ale Challenger-ului (numărate de bază la pornirea antrenării lui) |
| `ChampionTruePositives`, `…FalseNegatives`, `…FalsePositives`, `…TrueNegatives` | int NULL | La `done`: Champion-ul pe setul de test de acum; sumele se potrivesc cu `TestDefectCount` / `TestOkCount` |
| `ChallengerTruePositives`, … (patru) | int NULL | La `done`: **copiate de bază** din `Models` |
| `ChampionAurocPermyriad` | smallint NULL, 0–10000 | |
| `ChampionReport` | nvarchar(max) NULL | Rezultatul jobului `model_evaluation`, JSON, cel mult 262144 de unități |
| `Decision` | varchar(8) NULL | `promoted` sau `kept`; nenul exact la `done` |
| `ReasonCode` | varchar(40) NULL | Litere mici ASCII, cifre, `_`. La `kept`: `more_missed_defects` sau `not_better`; la `failed`: codul dat de aplicație; `NULL` la `promoted`, `cancelled`, `running`, `abandoned` |
| `StartedByUserId` | int (FK `Users`) | |
| `StartedAt`, `FinishedAt` | datetime2(3), datetime2(3) NULL | `FinishedAt` `NULL` exact la `running` |

Se păstrează cele mai noi 50 de re-antrenări pe proiect.

Funcții interne:

- `internal.ufn_HammingDistance(@A bigint, @B bigint)` — numărul de biți diferiți (0–64).
  Trebuie să meargă pe SQL Server 2019 (fără `BIT_COUNT`).
- `internal.ufn_TestSetStamp(@ProjectId int)` — SHA-256 peste un text canonic al pozelor de
  test ale proiectului (`ImageId`, `Label`; după `ImageId`), construit ca în
  `internal.ufn_DatasetStamp`. Se schimbă exact când se schimbă mulțimea pozelor de test sau
  eticheta uneia dintre ele.

### Proceduri

**`usp_Feedback_Add`** — orice utilizator activ (`internal.usp_Session_RequireUser`).
Parametri: `@InspectionId bigint, @Label varchar(7), @FileKey uniqueidentifier,
@Sha256 binary(32), @PerceptualHash bigint, @FileSize bigint, @MaskKey uniqueidentifier NULL,
@MaskSha256 binary(32) NULL, @DefectPixels int NULL`.
Rezultat: `Status, FeedbackId, Outcome, ImageId, PendingCount, RetrainThreshold` (cele din urmă
`NULL` când starea nu este 0).

- 2: orice parametru obligatoriu `NULL`; `@Label` altceva decât `ok` / `defect`; `@FileKey` zero
  sau deja folosită în `Images`; `@FileSize` în afara 1 – 8 388 608; cei trei parametri de mască
  nu sunt toți `NULL` sau toți dați; mască dată cu `@Label = 'ok'`; `@DefectPixels` în afara
  1 – 262144; `@MaskKey` zero sau deja folosită în `Annotations`.
- 4: inspecția nu există (sau a fost ștearsă). 6: proiectul ei este arhivat. 3: inspecția are
  deja un feedback. 5: proiectul are deja 20 000 de poze (limita unei antrenări).
- La 0, sub blocarea proiectului, într-o singură tranzacție:
  - `Outcome = 2` dacă proiectul are o poză cu `Sha256 = @Sha256`;
  - altfel `Outcome = 3` dacă există în proiect o poză cu `Split = 'test'` la distanță Hamming
    ≤ 5 de `@PerceptualHash`;
  - altfel `Outcome = 1`: se scrie rândul din `Images` cu `Source = 'feedback'`,
    `Split = 'train'`, `Format = 'png'`, `Width = Height = 512`, `Label = @Label`,
    `OriginalName` = numele din inspecție dacă are cel mult 150 de caractere, altfel
    `feedback-<InspectionId>.png`; `GroupKey` = grupul celei mai apropiate poze de antrenare la
    distanță ≤ 5 dacă acel grup are mai puțin de 8 poze, altfel un GUID nou. Dacă s-a dat o
    mască, se scrie și rândul din `Annotations`.
  - În toate cele trei cazuri se scrie rândul din `FeedbackItems` și se aplică regula celor
    10 000.
  - `PendingCount` este numărul de feedback-uri în așteptare de după scriere.
- Baza nu poate verifica amprenta, hash-ul sau masca (vin de la client); verifică tot ce poate
  număra și impune partea (`train`) și legătura cu o inspecție reală, o singură dată.

**`usp_Retraining_Queue_List`** — orice utilizator activ. Fără alți parametri. Rezultat:
`Status`; apoi câte un rând pentru fiecare proiect nearhivat **care are un Champion**, după
nume: `ProjectId, Name, RetrainThreshold, PendingCount, IsDue bit`. `IsDue = 1` când
`RetrainThreshold > 0`, `PendingCount >= RetrainThreshold` și proiectul nu are o antrenare vie.
Citește fără tranzacție și fără `FORCESEEK` (ca listele din 005).

**`usp_Retraining_SetThreshold`** — Admin. `@ProjectId int, @Threshold int`. 2: `NULL` sau în
afara 0 – 10000. 4, 6. Aceeași valoare → 0 fără scriere. Nu schimbă `UpdatedAt`.

**`usp_Retraining_Begin`** — Admin. `@ProjectId int, @Trigger tinyint`. Rezultat:
`Status, RetrainingId, FeedbackCount, ChampionModelId, ChampionVersion, Seed,
MaxMissRatePermille` (ultimele două: ale rulării care a produs Champion-ul).
`MaxMissRatePermille` este `NULL` când acea rulare a folosit regula automată a pragului
(migrarea 010 face coloana din `TrainingRuns` opțională; procedura nu a fost schimbată, fiindcă
întoarce coloana așa cum este). `NULL` aici este un răspuns complet, nu unul lipsă: aplicația
re-antrenează cu regula automată.

- 2: `NULL`, `@Trigger` altceva decât 1 sau 2. 4, 6.
- 5: proiectul nu are Champion; sau `@Trigger = 1` și re-antrenarea nu este datorată
  (`RetrainThreshold = 0` sau `PendingCount < RetrainThreshold`).
- 7: proiectul are o antrenare vie.
- La 0: orice re-antrenare `running` mai veche a proiectului devine `abandoned`; se scrie rândul
  nou (`running`, `TestStamp`, Champion-ul); toate feedback-urile în așteptare primesc
  `RetrainingId`; regula celor 50.

**`usp_Retraining_Finish`** — Admin. `@RetrainingId bigint, @State varchar(10),
@ReasonCode nvarchar(41)`. `@State` este `failed` (cu `@ReasonCode` obligatoriu, forma
verificată) sau `cancelled` (`@ReasonCode` `NULL`); altfel 2. 4. 5: re-antrenarea nu mai este
`running`. Merge și pe un proiect arhivat (doar închide rândul).

**`usp_Retraining_Complete`** — Admin. `@RetrainingId bigint, @ChallengerModelId bigint,
@ChampionTruePositives int, @ChampionFalseNegatives int, @ChampionFalsePositives int,
@ChampionTrueNegatives int, @ChampionAurocPermyriad smallint NULL, @ChampionReport nvarchar(max)`.
Rezultat: `Status, Decision, ReasonCode`; apoi (doar la 0) cheile `ModelKey` ale modelelor șterse.

- 2: `NULL` (în afară de AUROC), numere negative, AUROC în afara 0 – 10000, raport care nu este
  JSON sau depășește limita; sumele Champion-ului diferite de `TestDefectCount` / `TestOkCount`
  ale Challenger-ului (verificat sub blocări, **după** cele patru motive de 5: un set de test
  schimbat în timpul antrenării schimbă de obicei și sumele, iar răspunsul pentru el este
  `test_set_changed`).
- 4: re-antrenarea sau modelul nu există. 6.
- 5, cu motivul în `ReasonCode` și **fără nicio scriere** (aplicația închide apoi re-antrenarea
  cu `_Finish`):
  - `not_running` — re-antrenarea nu mai este `running`;
  - `challenger_invalid` — modelul nu este al proiectului, nu este în starea `challenger` sau
    rularea lui a pornit înaintea re-antrenării;
  - `champion_changed` — Champion-ul proiectului nu mai este cel de la pornire;
  - `test_set_changed` — `internal.ufn_TestSetStamp` de acum diferă de cel de la pornire.
    (Neacoperit: o etichetă de test schimbată și apoi schimbată înapoi între cele două
    măsurători lasă aceeași amprentă și aceleași sume. Cere două corecturi inverse ale unui
    Admin în timpul unei singure antrenări.)
- La 0, într-o singură tranzacție: decizia (`promoted` dacă
  `ChallengerFN <= ChampionFN` și `ChallengerTP + ChallengerTN > ChampionTP + ChampionTN`,
  altfel `kept` cu `more_missed_defects`, când `ChallengerFN > ChampionFN`, sau `not_better`);
  rândul devine `done` cu toate numerele; la `promoted`, Champion-ul devine `archived`,
  Challenger-ul devine `champion` și se aplică regula celor 3 arhivate (ca `_SetChampion`).

**`usp_Retraining_List`** — Admin. `@ProjectId int`. `Status`; apoi cel mult 20 de rânduri, cele
mai noi întâi: `RetrainingId, State, Trigger, FeedbackCount, StartedAt, FinishedAt, StartedBy`
(numele contului), `Decision, ReasonCode, ChampionVersion, ChallengerVersion, TestOkCount,
TestDefectCount`, cele patru numere ale Champion-ului și cele patru ale Challenger-ului. Merge
și pe un proiect arhivat.

**Ce garantează baza și ce nu.** Garantează că o poză din feedback este în antrenare și nu este
(după amprenta primită) copia unei poze de test; că un feedback aparține unei inspecții reale
și este unul singur; că doar un Admin pornește și închide o re-antrenare; că cele două matrice
de confuzie comparate au mărimea setului de test numărat de ea și că setul de test nu s-a
schimbat între pornire și decizie; că regula de promovare este aplicată de ea, nu de client, și
că promovarea este atomică. Nu poate verifica faptul că predicțiile au fost făcute cinstit.

## Baza de date (migrarea 011): retragerea unui feedback

`SchemaInfo.ExpectedVersion` devine 11. Migrarea adaugă un tabel și o procedură și rescrie
`usp_Feedback_Add` și `usp_Retraining_Queue_List`, fiecare cu o singură schimbare (mai jos); nu
schimbă niciun alt obiect și niciun rând. Regulile comune sunt cele de mai sus.

**`usp_Feedback_Add` (schimbarea din 011).** La starea 3 coloana `FeedbackId` a răspunsului
poartă id-ul feedback-ului pe care inspecția îl are deja (celelalte coloane rămân `NULL`), ca
pagina care arată un feedback „deja confirmat” să îl poată numi la retragere. Tot restul
procedurii (verificări, ordine, ce scrie și ce întoarce la celelalte stări) este textul din 009.

**`usp_Retraining_Queue_List` (schimbarea din 011).** Numărarea pozelor în așteptare citește
`FeedbackItems` doar prin `IX_FeedbackItems_Project` (indicație `FORCESEEK`; indexul conține
toate coloanele citite). Fără indicație, planul putea număra prin `IX_FeedbackItems_Image` și
căuta apoi fiecare rând în cheia primară: lista ținea atunci cheia unui index cât aștepta
rândul din celălalt, iar o procedură care șterge un rând de feedback le blochează în ordinea
inversă – un deadlock între listă și `usp_Feedback_Undo`, întâlnit în testele de curse, posibil
la fel cu `usp_Images_Delete` (cascada) și cu regula celor 10 000 din `usp_Feedback_Add`. Ce
verifică și ce întoarce procedura este neschimbat. Din același motiv, cele două citiri pe care
`usp_Feedback_Undo` le face înaintea blocării proiectului trec fiecare printr-un singur index.

`dbo.FeedbackUndos` — urma retragerilor. Fără drepturi pentru login-ul aplicației; primește
rânduri doar din `usp_Feedback_Undo`, cu sesiune validă, câte unul pentru un rând real șters din
`FeedbackItems` (`FeedbackId` este unic în tabel); se păstrează cele mai noi 1 000 pe proiect
(același apel le șterge pe cele mai vechi). O retragere repetată nu scrie nimic.

| Coloană | Tip | Reguli |
|---|---|---|
| `UndoId` | bigint IDENTITY (PK) | |
| `ProjectId` | int (FK `Projects`) | index pe (`ProjectId`, `UndoId` DESC) |
| `FeedbackId`, `InspectionId` | bigint | Ale rândului șters (fără chei externe); `FeedbackId` unic (indexul unic `UQ_FeedbackUndos_Feedback`, care include `ProjectId` și `InspectionId`) |
| `Label` | varchar(6) | `ok` sau `defect`: ce se confirmase |
| `Outcome` | tinyint | 1, 2 sau 3, al rândului șters |
| `ImageId` | bigint NULL | Poza scoasă din dataset de această retragere (fără cheie externă: rândul ei nu mai există); `NULL` când nu s-a scos nicio poză; nenul doar cu `Outcome = 1` |
| `StorageKey`, `FileKey`, `Format` | uniqueidentifier, uniqueidentifier, varchar(4), toate NULL | Fișierele pozei scoase, exact cum le-a întors retragerea; nenule toate trei exact când `ImageId` este nenul (`CK_FeedbackUndos_Files`); `Format` unul dintre `jpg`, `png`, `bmp`, `webp` |
| `MaskKey` | uniqueidentifier NULL | Masca pozei scoase, dacă avea o adnotare; `NULL` fără poză |
| `GivenByUserId`, `GivenAt` | int (FK `Users`), datetime2(3) | Cine dăduse feedback-ul și când |
| `UndoneByUserId`, `UndoneAt` | int (FK `Users`), datetime2(3) | Utilizatorul sesiunii, pus de bază (UTC) |

**`usp_Feedback_Undo`** — orice utilizator activ (`internal.usp_Session_RequireUser`); dreptul
asupra feedback-ului se hotărăște sub blocări, din sesiune. Parametri: `@InspectionId bigint,
@FeedbackId bigint` (amândoi trebuie să fie ai aceluiași rând; inspecția însăși poate să nu mai
existe). Rezultat: `Status, StorageKey, FileKey, Format, MaskKey, PendingCount,
RetrainThreshold` (toate `NULL` când starea nu este 0; cheile de fișiere `NULL` și când nu s-a
scos nicio poză; `MaskKey` doar dacă poza avea o adnotare).

- 2: `@InspectionId` sau `@FeedbackId` `NULL`.
- 4: nu există un feedback cu acest `FeedbackId` la această inspecție (nici nu a existat, id-ul
  este al altei inspecții, a ieșit din cele 10 000 păstrate) și nici rândul retragerii lui nu
  poate fi folosit de apelant (mai jos).
- 0 fără nicio scriere, **repetarea unei retrageri deja făcute:** feedback-ul nu mai există,
  `FeedbackUndos` are rândul lui cu aceeași inspecție, iar apelantul este cel care l-a retras
  sau un Admin. Răspunsul are cheile păstrate în acel rând (fiecare doar dacă niciun rând din
  `Images` nu are acel `FileKey`, respectiv nicio adnotare acel `MaskKey`) și coada de acum a
  proiectului. Altcineva primește 4, ca și după ce rândul a ieșit din cele 1 000.
- 8: feedback-ul a fost dat de alt utilizator și sesiunea nu este a unui Admin (rolul se citește
  din sesiune, sub blocări).
- 6: proiectul este arhivat.
- 5: poza a fost luată de o re-antrenare (`RetrainingId` nenul); sau rândul din `Images` numit
  de feedback nu este poza adăugată de el (alt proiect, `Source` altul decât `feedback`, `Split`
  altul decât `train`, alt autor sau altă clipă); sau feedback-ul are o poză în dataset și
  proiectul are o antrenare `succeeded` cu `StartedAt >= CreatedAt` al feedback-ului
  („Decizii”). Nu se scrie nimic.
- 7: feedback-ul are o poză în dataset, iar proiectul are o re-antrenare `running`, o antrenare
  vie sau o antrenare `running` cu `StartedAt >= CreatedAt` al feedback-ului, oricât de vechi
  i-ar fi lease-ul. Nu se verifică pentru un feedback fără poză.
- La 0, sub blocarea proiectului, într-o singură tranzacție: dacă feedback-ul are o poză, se
  șterg adnotarea ei și rândul din `Images`; se șterge rândul din `FeedbackItems`; se scrie
  rândul din `FeedbackUndos` (cu cheile fișierelor) și se aplică regula celor 1 000.
  `PendingCount` este numărul de feedback-uri în așteptare de după ștergere.
- Două retrageri ale aceluiași feedback, o retragere și un feedback nou, o retragere și
  pornirea unei re-antrenări sau a unei antrenări se așteaptă una pe alta pe rândul proiectului:
  a doua retragere găsește rândul primei (0 fără scriere pentru același utilizator sau un
  Admin, altfel 4), feedback-ul nou vede inspecția liberă doar după retragere și primește alt
  id, iar pornirea fie a luat poza (retragerea răspunde apoi 7 sau 5), fie o numără fără ea.
- **Blocări.** Adnotarea pozei se citește cu `UPDLOCK`, fără `HOLDLOCK`: o adnotare a unei poze
  este scrisă, schimbată sau ștearsă doar de o tranzacție care ține rândul proiectului pozei
  (`usp_Annotations_Save`, `usp_Annotations_Delete`, `usp_Images_SetLabel`, `usp_Images_Delete`,
  `usp_Feedback_Add`, această procedură), iar retragerea îl ține, deci nimic nu poate apărea sub
  acea cheie înainte ca poza să fie ștearsă. O blocare de interval pentru o poză fără mască ar
  fi acoperit cheile adnotărilor altor proiecte și le-ar fi făcut `usp_Annotations_Save` să
  aștepte.

## Serverul ML: jobul `model_evaluation`

Cod în `ml/licenta_ml/retraining/`. Măsoară un model păstrat pe o listă de poze de test, cu
exact codul cu care antrenarea își măsoară modelul (etapa `testing`), deci pentru același model
și aceleași poze dă aceleași numere ca raportul antrenării.

Parametri:

```json
{
  "model_dir": "projects/<32 hex>/models/<32 hex>",
  "sha256": { "patchcore": "<64 hex>", "segformer": "<64 hex>", "unetpp": "<64 hex>", "meta": "<64 hex>" },
  "defect_types": [ { "class_index": 1, "active": true } ],
  "images": [
    { "id": 1024, "path": "projects/<32 hex>/work/<32 hex>.png", "label": "defect",
      "split": "test", "mask_path": "projects/<32 hex>/masks/<32 hex>.png", "group": 17 }
  ]
}
```

- `model_dir` și `sha256`: aceleași reguli ca la `POST /inference/sessions`.
- `defect_types` și `images`: aceleași reguli ca la `training`, în plus **fiecare imagine are
  `split` = `test`**, aceeași cheie de proiect ca `model_dir`, iar lista are cel puțin o poză
  `ok` și una `defect`. Orice abatere: `422 invalid_request`.
- **Tipurile marcate `active` trebuie să fie exact clasele modelului**; altfel jobul eșuează cu
  `model_unavailable`. Aplicația trimite deci toate tipurile proiectului cu `active` = „este una
  dintre clasele modelului măsurat” (clasele sunt în raportul păstrat al modelului,
  `dataset.defect_types`), nu cu starea de acum a tipului: un Admin poate adăuga sau dezactiva
  un tip după antrenarea Champion-ului, iar matricea de confuzie nu depinde de asta.

Etape: `loading_models`, `testing`. Anularea este verificată la fiecare imagine.

Rezultat: `engine_version`, `duration_seconds`, `device` și obiectul `test`, cu exact forma și
regulile obiectului `test` din rezultatul jobului `training`:

```json
{ "engine_version": "0.10.0", "duration_seconds": 4.2, "device": "cuda", "test": { "images": 76, "…": "…" } }
```

Coduri de eșec ale jobului: `model_unavailable` (fișier lipsă, hash diferit, conținut invalid),
`dataset_unreadable`, `torch_unavailable`, `out_of_memory`, `internal_error`. Jobul nu scrie
nimic pe disc și eliberează memoria plăcii video la sfârșit. Ca orice job, nu rulează cât
există o sesiune de inspecție (`409 gpu_busy`).

## Aplicația

### `Licenta.Core/Feedback` — `IFeedbackService`

`SubmitAsync(project, result, label, maskPng)`:

1. Rezultatul trebuie să fie înregistrat (`InspectionId` nenul). Citește copia de lucru a
   inspecției de pe disc (cel mult 8 MiB, `StoredPng.IsWorkSized`); lipsa ei este
   `FeedbackStatus.ImageUnavailable`.
2. Calculează SHA-256 al fișierului și amprenta perceptuală a pozei decodate
   (`ImageProcessor`, aceeași ca la import).
3. La NOK cu mască: masca este decodată (`MaskCodec`), trebuie să aibă 512×512 și doar valori
   dintre `ClassIndex`-urile proiectului (altfel `InvalidInput`); pixelii unui tip **dezactivat**
   între timp sunt șterși (datasetul ține doar tipuri active, iar utilizatorul a desenat cu
   tipurile modelului încărcat); este recodată de aplicație înainte de scriere (nu se scriu
   octeții primiți). O mască fără niciun pixel rămas este tratată ca „fără mască”.
4. Scrie fișierele (original, copie de lucru, mască), apoi apelează `usp_Feedback_Add`. Apelul
   către bază nu se anulează odată trimis. La orice stare diferită de 0 și la `Outcome` 2 sau 3
   șterge fișierele scrise.
5. Întoarce starea, `Outcome`, coada proiectului (`PendingCount`, `RetrainThreshold`) și
   `FeedbackId`: al feedback-ului scris, la 0, sau al celui existent, la `AlreadyGiven` (3). Un
   răspuns 0 sau 3 fără id încalcă contractul (`DataAccessException`).

Totul rulează pe fir de fundal. Tipurile de defecte active se citesc cu
`usp_Inspection_Champion_Get` (accesibilă și Operatorului).

`UndoAsync(result, feedbackId)` — retragerea feedback-ului numit, al unui rezultat înregistrat:

1. Rezultatul trebuie să fie înregistrat (`InspectionId` nenul) și `feedbackId` pozitiv, altfel
   `InvalidInput`, fără niciun apel; fără sesiune, `NotAuthorized`. Nimic nu se șterge local
   înaintea răspunsului bazei.
2. Apelează `usp_Feedback_Undo` cu inspecția și feedback-ul. Apelul nu se anulează odată trimis.
   Dacă apelul eșuează (`DataAccessException`), rezultatul este necunoscut și nu se șterge
   niciun fișier. **O nouă încercare numește același feedback:** dacă retragerea fusese
   făcută, baza răspunde cu același succes și cu aceleași chei, fără să scrie nimic, iar
   fișierele sunt șterse atunci; dacă nu fusese, este făcută acum. Nu poate atinge un feedback
   dat între timp pe aceeași inspecție, care are alt id.
3. La 0 cu chei de fișiere: șterge originalul, copia de lucru și masca, cu cheile primite de la
   bază. Un fișier care nu poate fi șters se notează în log și nu schimbă rezultatul.
4. Întoarce starea (`FeedbackUndoStatus`: `Done`, `NotAuthorized`, `InvalidInput`, `NoFeedback`
   (4), `NotOwner` (8), `ProjectUnavailable` (6), `AlreadyUsed` (5), `TrainingRunning` (7)),
   dacă s-a scos o poză și coada proiectului.

### `Licenta.Core/Retraining` — `IRetrainingService`

`RunAsync(projectId, trigger, progress, renewSession, cancellationToken)`:

1. Refuză fără nicio scriere dacă o inspecție rulează în aplicație
   (`InspectionActivity.IsInspecting` → `RetrainingStatus.InspectionRunning`).
2. `usp_Retraining_Begin`. 5 → `NotDue` (la automat) sau `NoChampion`; 7 → `AlreadyRunning`.
3. Dacă proiectul nu are o evaluare actuală a datasetului, rulează evaluarea
   (`IDatasetEvaluationService.EvaluateAsync`). Verdict roșu → `_Finish(failed,
   'evaluation_red')`, stare `EvaluationRed`.
4. `ITrainingService.TrainAsync` cu seed-ul și rata întoarse de `_Begin` (fără rată = regula
   automată a pragului). Orice alt rezultat
   decât `Done` cu starea `Challenger` → `_Finish` (`cancelled` la anulare, altfel `failed` cu
   codul `training_<stare>`), iar starea antrenării este întoarsă apelantului.
5. Citește datasetul (`DatasetSnapshotReader`), păstrează pozele de test, citește Champion-ul
   (`usp_Models_Get`; clasele lui se iau din raportul păstrat), verifică pe disc hash-urile și mărimile fișierelor lui, rulează jobul
   `model_evaluation` și citește rezultatul strict (aceleași reguli ca obiectul `test` al
   antrenării: `TrainingReportJson`); numărul de poze trebuie să fie cel trimis.
6. `usp_Retraining_Complete`. La 0 șterge folderele modelelor întoarse ca șterse. La 5 închide
   cu `_Finish(failed, <motivul>)`.
7. Apelurile `_Finish` și `_Complete` nu se anulează odată trimise și urmează regula sesiunii
   de la antrenare (`renewSession`: sesiune încheiată → așteaptă o autentificare nouă și repetă).

Progresul are etapele: `Preparing`, `EvaluatingDataset`, `Training` (cu progresul antrenării),
`MeasuringChampion`, `Deciding`. O anulare în orice etapă închide re-antrenarea ca `cancelled`.

Celelalte metode: `ListQueueAsync` (coada tuturor proiectelor), `SetThresholdAsync`,
`ListAsync(projectId)` (istoricul, cu metricile recalculate din matricele de confuzie:
`TrainingMetrics`).

### Paginile

**Inspection.** Pentru rezultatul ales (înregistrat, fără feedback dat în această fereastră):
butoanele **OK** și **NOK**. OK trimite feedback-ul imediat. NOK deschide panoul Brush rapid:
poza cu masca prezisă deja desenată, tipul de defect activ, pensulă / radieră / mărime, „Save”
(cu masca, dacă are pixeli) și „Cancel”. După trimitere, rândul din listă arată ce s-a
confirmat, iar bara de informații spune rezultatul: salvat (cu „M din N până la re-antrenare”
când pragul nu este 0), neadăugat pentru că poza există deja sau este aproape identică cu una
de test, ori deja confirmat. La cameră, butoanele apar doar pentru un rezultat înregistrat.

Pentru un rezultat marcat ca confirmat (în această fereastră sau „deja confirmat”), cardul
arată butonul **„Undo”**. Rândul ține `FeedbackId` primit de la bază odată cu marcajul (la
trimitere sau la „deja confirmat”); fără el butonul nu este oferit. Butonul cere o confirmare,
apoi apelează `UndoAsync` cu id-ul pe care rândul îl avea la apăsare (dacă între timp rândul
arată alt feedback, nu se trimite nimic). La `Done` și la `NoFeedback` (feedback-ul numit nu mai
există) marcajul rândului dispare și butoanele OK / NOK apar din nou; bara de informații spune
că feedback-ul a fost retras (cu coada, când o poză a fost scoasă și pragul nu este 0).
Refuzurile au fiecare mesajul lor: feedback-ul altui utilizator, poza deja folosită de o
antrenare sau de o re-antrenare (trimite la un Admin, pagina Dataset), o antrenare sau
re-antrenare în curs (se încearcă mai târziu). Butonul nu este activ cât se trimite ceva sau cât
este deschis panoul Brush. Interfața nu știe al cui este un feedback „deja confirmat”: butonul
apare, iar baza hotărăște.

Lista păstrează cele mai noi 500 de rezultate. **Rândul selectat nu iese din listă cât este
selectat** (și nici cel marcat în panoul Brush): limita se aplică celorlalte, de la cel mai
vechi, deci lista rămâne de cel mult 500 de rânduri, iar cardul de feedback lucrează în
continuare pentru rândul ales, oricât de lungă este rularea.

Care este „rezultatul ales”: rândul selectat în listă, când există unul. **Cât rulează o
inspecție, doar un rând selectat** — ce se vede atunci se schimbă cu fiecare poză, iar un
răspuns nu are voie să ajungă pe alt rezultat decât cel numit pe card în clipa apăsării (fără
rând selectat, butoanele nu apar). Cu nimic în rulare și fără selecție, rezultatul afișat. La
sfârșitul unei rulări pagina arată din nou rândul selectat. Cardul numește mereu poza la care
se referă, iar cât este deschis panoul Brush lista este blocată.

**Training.** Un card „Re-training” pentru proiectul ales: pozele în așteptare și pragul (câmp
numeric + „Save”, Admin), butonul „Retrain now” (cere confirmare), progresul pe etape și
butonul de oprire comune cu antrenarea, istoricul re-antrenărilor (declanșare, decizie cu
motivul ei, corecte / ratate pentru Champion și Challenger). Cât rulează o re-antrenare,
antrenarea manuală este blocată și invers. „Make champion” este oferit și pentru un model
arhivat (readucerea Champion-ului vechi).

**Pornirea automată.** `ShellViewModel` întreabă periodic (la un minut) și, pentru un Admin cu
fereastra neblocată, pornește re-antrenarea primului proiect datorat (`IRetrainingTrigger`,
implementat de view-model-ul paginii Training) dacă nu rulează nicio inspecție, antrenare,
evaluare sau re-antrenare în această fereastră. Verificarea se face și imediat după oprirea
unei inspecții și după un feedback care atinge pragul. Pornirea este anunțată în bara de
informații a paginii Training și în log; se poate opri ca orice antrenare. O pornire automată
refuzată sau eșuată nu se repetă în aceeași fereastră pentru același proiect decât după ce
coada lui se schimbă.

## Teste cerute de plan

| Cerință | Unde |
|---|---|
| Challenger mai slab nu este promovat | SQL (`_Complete`, fiecare ramură a regulii) și serviciul cu depozit fals |
| Challenger mai bun este promovat | la fel |
| O imagine din feedback nu ajunge niciodată în test | SQL: partea scrisă de bază, constrângerea, refuzul lângă o poză de test; serviciul: fișierele șterse la `Outcome` 3 |
| Promovare întreruptă la jumătate lasă Championul intact | SQL: o eroare provocată în tranzacția lui `_Complete` nu lasă nicio schimbare; serviciul: eșec între antrenare și decizie → Champion neschimbat, re-antrenare închisă |
| Retragerea unui feedback nu atinge setul de test și nicio altă poză | SQL: fiecare stare, proprietar / alt Operator / Admin, poză folosită sau antrenare în curs, un `ImageId` schimbat de mână spre o poză de test sau importată → 5 fără scriere, poza și adnotarea chiar dispar, coada scade, feedback din nou după retragere, curse retragere + feedback și retragere + pornire; serviciul: rândul înaintea fișierelor, chei de la bază, fișier rămas; view-model: buton, confirmare, starea de după |
| O retragere trimisă din nou nu atinge un feedback dat între timp | SQL: retragere, feedback nou al altui utilizator, aceeași retragere din nou cu id-ul vechi → același succes cu aceleași chei, nimic scris, feedback-ul nou și poza lui neatinse; perechi (`FeedbackId`, `InspectionId`) nepotrivite → 4; repetarea de către altcineva sau după ieșirea din cele 1 000 → 4; chei refolosite de un rând nu sunt întoarse; serviciul și view-model-ul: a doua încercare poartă același id |
| O poză din care a învățat un model nu se retrage | SQL: antrenare `succeeded` pornită după feedback → 5 fără scriere; antrenare `running` pornită după feedback, chiar cu lease expirat → 7; feedback dat după pornire sau rulare eșuată → 0 |
| O retragere nu face alt proiect să aștepte | SQL: cu retragerea oprită în mijlocul tranzacției, `usp_Annotations_Save` pe o poză mai nouă a altui proiect se termină |
| Lista cozii nu intră în deadlock cu o retragere | SQL: cursele retragere + pornire + listă (niciun apel nu are voie să eșueze) și lista citită cât un rând de feedback este ținut de altă tranzacție |
