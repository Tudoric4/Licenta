# Proiecte și dataset — proiectare și contract

Document de referință pentru Pasul 4. Partea SQL (`db/migrations/003_projects_dataset.sql`) și
partea C# (`Licenta.Core/Dataset`, `Licenta.Core/Data`) se scriu după acest contract. Dacă una
dintre ele trebuie să devieze, se corectează întâi documentul.

## Ce stă unde

- **Metadatele** (proiecte, tipuri de defecte, imagini, adnotări) stau în SQL Server.
- **Fișierele** (originalul, copia de lucru 512×512, masca) stau pe disc, sub rădăcina de date
  (`Storage:DataRoot`, implicit `%LOCALAPPDATA%\Licenta\data`), care aparține unui singur cont
  Windows.
- Baza de date **nu păstrează căi**. Păstrează chei (GUID-uri), iar calea se construiește
  mereu în aplicație, din chei și dintr-o extensie aleasă dintr-o listă fixă:

| Fișier | Cale relativă la rădăcina de date |
|---|---|
| Originalul, neschimbat | `projects/<StorageKey>/original/<FileKey>.<jpg\|png\|bmp\|webp>` |
| Copia de lucru | `projects/<StorageKey>/work/<FileKey>.png` |
| Masca | `projects/<StorageKey>/masks/<MaskKey>.png` |

  GUID-urile se scriu cu 32 de cifre hexazecimale, fără cratime. Motivul: o cale păstrată în
  bază ar putea fi scrisă de un alt client (`..\..\ceva`) și urmată apoi pe alt calculator;
  o cale construită din GUID-uri nu poate ieși din folderul proiectului.

Abatere de la `docs/plan.md`, care cerea „cale relativă” în `Images`: înlocuită de `FileKey` +
`Format`, din motivul de mai sus.

## Reguli comune

- Toate procedurile sunt în schema `app`, primesc `@SessionToken binary(32)` și cer o sesiune
  validă cu rolul **Admin** (`internal.usp_Session_RequireAdmin`). Rolul nu vine de la client.
- Regulile din antetul migrării 002 rămân valabile: nicio procedură nu rulează într-o
  tranzacție a apelantului (eroarea 50002), parametrii se copiază în variabile locale în
  primele instrucțiuni (token-ul doar ca SHA-256), fără SQL dinamic, fără `OPTION (RECOMPILE)`.
- Un apel fără sesiune validă nu scrie nimic. Tabelele noi pot fi scrise doar de un Admin.
- Fiecare procedură întoarce un rând cu `Status tinyint`. Procedurile de listare întorc întâi
  acel rând, apoi (doar pentru `Status = 0`) rândurile cerute, în al doilea set de rezultate.

| Status | Nume | Înțeles |
|---|---|---|
| 0 | Done | Operația s-a făcut (sau starea cerută exista deja) |
| 1 | Unauthorized | Sesiune invalidă sau fără rol de Admin |
| 2 | InvalidInput | Un parametru nu respectă regulile de mai jos |
| 3 | Duplicate | Numele este folosit sau proiectul are deja o imagine cu același conținut |
| 4 | NotFound | Proiectul, tipul de defect sau imaginea nu există |
| 5 | Conflict | Specific fiecărei proceduri, vezi tabelul ei |
| 6 | Archived | Proiectul este arhivat; nimic din el nu se poate schimba |

Ordinea verificărilor: 1, apoi 2, apoi 4, apoi 6, apoi 3 și 5 (3 înaintea lui 5).

Fiecare parametru text este declarat cu un caracter mai lung decât coloana lui
(`@Name nvarchar(101)`, `@Format varchar(5)` etc.), iar clientul îl trimite la fel. SQL Server
taie fără eroare un parametru prea lung, deci altfel un nume de 101 caractere ar ajunge ca
unul valid de 100; așa ajunge întreg și primește 2.

Fiecare procedură care scrie verifică din nou, sub blocările ei, că apelantul mai este un Admin
activ cu sesiune validă (ca `usp_Users_Create` din migrarea 002).

Valori text, comparate exact (colaționare binară, fără spații la sfârșit):

| Coloană | Valori |
|---|---|
| `Label` | `ok`, `defect` |
| `Source` | `file`, `camera`, `feedback` |
| `Split` | `train`, `test` |
| `Format` | `jpg`, `png`, `bmp`, `webp` |

Reguli de validare, aceleași în `DatasetRules` (C#) și în bază:

- Nume de proiect: 1–100 caractere după tăierea spațiilor de la capete, fără caractere de
  control; unic, fără deosebire de majuscule.
- Descriere: `NULL` sau 1–500 caractere, fără caractere de control și fără spații la capete.
- `TestPercent`: 5–50 (implicit 20). Se alege la creare și nu se mai schimbă.
- Zona de interes (ROI): patru numere în zecimi de miime din lățimea / înălțimea imaginii
  (0–10000): `X ≥ 0`, `Y ≥ 0`, `Width ≥ 500`, `Height ≥ 500`, `X + Width ≤ 10000`,
  `Y + Height ≤ 10000`. Toate patru `NULL` = fără ROI.
- Nume de tip de defect: 1–60 caractere, aceleași reguli; unic în proiect. Cel mult 32 de
  tipuri pe proiect.
- Numele original al fișierului (doar pentru afișare): 1–150 caractere, fără caractere de
  control. Poate începe cu un spațiu (un nume de fișier Windows poate).
- „Fără spații la capete” și „caractere de control” înseamnă exact ce înseamnă în .NET
  (`string.Trim`, `char.IsControl`); regula este scrisă o singură dată în bază, în
  `internal.ufn_IsValidText`, folosită de constrângeri și de proceduri.
- Dimensiunile originalului: 16–12000 pe fiecare latură, cel mult 40 de milioane de pixeli.
  Mărimea fișierului: 1 – 52 428 800 octeți.

## Tabele

| Tabel | Coloane |
|---|---|
| `dbo.Projects` | `ProjectId` int IDENTITY (PK), `Name` nvarchar(100) unic, `Description` nvarchar(500) NULL, `IsArchived` bit, `StorageKey` uniqueidentifier unic, `TestPercent` tinyint, `RoiX`, `RoiY`, `RoiWidth`, `RoiHeight` int NULL, `CreatedByUserId` int (FK `Users`), `CreatedAt`, `UpdatedAt` datetime2(3) |
| `dbo.DefectTypes` | `DefectTypeId` int IDENTITY (PK), `ProjectId` (FK), `ClassIndex` tinyint 1–255, `Name` nvarchar(60), `IsActive` bit, `CreatedAt`; unic pe (`ProjectId`, `ClassIndex`) și pe (`ProjectId`, `Name`) |
| `dbo.Images` | `ImageId` bigint IDENTITY (PK), `ProjectId` (FK), `FileKey` uniqueidentifier unic, `Format`, `OriginalName` nvarchar(150), `Label`, `Source`, `Split`, `Sha256` binary(32), `PerceptualHash` bigint, `GroupKey` uniqueidentifier, `Width`, `Height` int, `FileSize` bigint, `CreatedByUserId`, `CreatedAt`; unic pe (`ProjectId`, `Sha256`); index pe (`ProjectId`, `GroupKey`) |
| `dbo.Annotations` | `ImageId` bigint (PK, FK `Images`), `MaskKey` uniqueidentifier unic, `MaskSha256` binary(32), `DefectPixels` int 1–262144, `UpdatedByUserId`, `UpdatedAt` |

Constrângeri care apără setul de test, indiferent de client:

- **Nicio procedură nu modifică `Split`.** Se scrie o singură dată, la `usp_Images_Add`.
- `CHECK (Source <> 'feedback' OR Split = 'train')`: o imagine venită din feedback nu poate fi
  în test.
- Toate imaginile cu același `GroupKey` (aproape-duplicate) au același `Split`: `usp_Images_Add`
  refuză (5) o imagine al cărei `Split` diferă de al grupului ei. Regula este impusă și de
  vederea indexată `dbo.ImageGroupSplits` (index unic pe proiect + grup), deci nu poate fi
  încălcată nici de o scriere care ocolește procedurile.

`ClassIndex` se atribuie o singură dată (cel mai mare din proiect + 1) și nu se refolosește;
tipurile de defecte nu se șterg, doar se dezactivează, pentru că valoarea lor apare în măști.

## Proceduri

`@SessionToken` este primul parametru al fiecăreia și nu mai este repetat.

| Procedură | Parametri | Rezultat | 5 = Conflict înseamnă |
|---|---|---|---|
| `usp_Projects_List` | `@IncludeArchived bit` | `Status`; apoi `ProjectId, Name, Description, IsArchived, StorageKey, TestPercent, RoiX, RoiY, RoiWidth, RoiHeight, CreatedAt, ImageCount, OkCount, DefectCount, TestCount, AnnotatedCount`, ordonate după `Name` | — |
| `usp_Projects_Create` | `@Name nvarchar(100), @Description nvarchar(500), @TestPercent tinyint` | `Status, ProjectId, StorageKey` | — |
| `usp_Projects_Update` | `@ProjectId int, @Name, @Description` | `Status` | — |
| `usp_Projects_SetArchived` | `@ProjectId int, @IsArchived bit` | `Status` (nu întoarce niciodată 6) | — |
| `usp_Projects_SetRoi` | `@ProjectId int, @RoiX, @RoiY, @RoiWidth, @RoiHeight int` (toate `NULL` = fără ROI) | `Status` | proiectul are deja imagini sau cel puțin un model (migrarea 007) |
| `usp_DefectTypes_List` | `@ProjectId int` | `Status`; apoi `DefectTypeId, ProjectId, ClassIndex, Name, IsActive`, după `ClassIndex` | — |
| `usp_DefectTypes_Add` | `@ProjectId int, @Name nvarchar(60)` | `Status, DefectTypeId, ClassIndex` | proiectul are deja 32 de tipuri |
| `usp_DefectTypes_Update` | `@DefectTypeId int, @Name nvarchar(60), @IsActive bit` | `Status` | — |
| `usp_Images_List` | `@ProjectId int, @AfterImageId bigint, @PageSize int` (1–500) | `Status`; apoi cel mult `@PageSize` rânduri cu `ImageId > @AfterImageId`, după `ImageId`: `ImageId, ProjectId, FileKey, Format, OriginalName, Label, Source, Split, Sha256, PerceptualHash, GroupKey, Width, Height, CreatedAt, MaskKey, DefectPixels` (ultimele două `NULL` fără adnotare) | — |
| `usp_Images_Add` | `@ProjectId int, @FileKey uniqueidentifier, @Format varchar(4), @OriginalName nvarchar(150), @Label varchar(6), @Source varchar(8), @Split varchar(5), @Sha256 binary(32), @PerceptualHash bigint, @GroupKey uniqueidentifier, @Width int, @Height int, @FileSize bigint` | `Status, ImageId` | grupul `@GroupKey` există în proiect cu alt `Split` |
| `usp_Images_SetLabel` | `@ImageId bigint, @Label varchar(6)` | `Status, MaskKey` (masca rămasă fără rând, dacă eticheta a devenit `ok`) | — |
| `usp_Images_Delete` | `@ImageId bigint` | `Status, StorageKey, FileKey, Format, MaskKey` | — |
| `usp_Annotations_Save` | `@ImageId bigint, @MaskKey uniqueidentifier, @MaskSha256 binary(32), @DefectPixels int` | `Status, MaskKey` (masca înlocuită, dacă exista) | imaginea are eticheta `ok` |
| `usp_Annotations_Delete` | `@ImageId bigint` | `Status, MaskKey` (masca ștearsă; `NULL` dacă nu exista) | — |

Precizări:

- `usp_Images_Add` acceptă doar `@Source` `file` sau `camera`; `feedback` (2) are procedura
  lui, `usp_Feedback_Add` (migrarea 009, `docs/feedback.md`), care scrie mereu `Split = 'train'`. `@FileKey` și `@GroupKey` nu pot fi GUID-ul zero. O cheie `@FileKey` deja
  folosită este 2 (clientul generează chei aleatoare; o coliziune nu este un caz normal).
- `usp_Annotations_Save` refuză (2) o cheie `@MaskKey` deja folosită de orice adnotare, inclusiv
  de masca actuală a aceleiași imagini: altfel cheia „veche” întoarsă ar face clientul să
  șteargă fișierul măștii în uz.
- Orice parametru `NULL` (în afara celor patru de la ROI și a descrierii) este 2;
  `@AfterImageId` negativ este 2.
- `usp_Projects_SetRoi` cu zona pe care proiectul o are deja întoarce 0 fără să scrie, chiar
  dacă proiectul are imagini sau modele.
- Din migrarea 007, `usp_Projects_SetRoi` refuză (5) și o zonă nouă când proiectul are cel puțin
  un model în `dbo.Models`, chiar fără imagini (de exemplu după ștergerea lor): un model a
  învățat geometria copiilor de lucru tăiate cu zona de la antrenare, iar inspecția taie
  imaginile noi cu zona curentă. Verificarea se face sub blocarea rândului proiectului, ca
  cea pentru imagini.
- Un proiect arhivat poate fi listat și dezarhivat; orice altă modificare întoarce 6.
- `usp_Projects_Update` și `usp_DefectTypes_Update` cu aceleași valori întorc 0 fără să scrie.
- Ordinea blocărilor: rândul din `dbo.Projects` (blocare de actualizare) înaintea oricărui
  rând din `DefectTypes`, `Images` sau `Annotations`.

## Fișierele și baza, împreună

Un fișier se scrie pe disc **înainte** de rândul lui din bază și se șterge **după** ce rândul
a dispărut. Dacă apelul către bază eșuează, clientul șterge fișierele abia scrise. Astfel un
rând din bază are mereu fișierele lui; invers, pot rămâne fișiere fără rând (aplicația s-a
închis între cei doi pași), care ocupă loc, dar nu sunt folosite de nimic.

- **Import:** original + copie de lucru scrise → `usp_Images_Add` → la refuz, fișierele se șterg.
- **Salvarea unei măști:** masca nouă se scrie sub o cheie nouă → `usp_Annotations_Save` →
  masca veche (cheia întoarsă) se șterge. O mască fără niciun pixel marcat nu se salvează:
  se apelează `usp_Annotations_Delete`.
- **Ștergerea unei imagini:** `usp_Images_Delete` → se șterg fișierele numite în rezultat.

Masca este un PNG de 512×512, un singur canal de 8 biți: 0 = fundal, k = tipul de defect cu
`ClassIndex = k`. Are aceeași geometrie ca și copia de lucru.

## Copia de lucru

Originalul se decodează (cu orientarea EXIF aplicată), se decupează la ROI dacă proiectul are
unul, se micșorează cu păstrarea proporțiilor până încape în 512×512 și se completează cu
negru până la pătrat. Rezultatul se salvează ca PNG. Formatul real al fișierului se citește
din conținut; extensia și numele primite nu contează.

## Setul fix de test

La adăugarea unei imagini aplicația decide o singură dată partea ei (`SplitPlanner`):

1. Se calculează o amprentă perceptuală de 64 de biți a copiei de lucru (dHash). Dacă există
   în proiect o imagine la distanță Hamming de cel mult 5 biți, noua imagine intră în grupul
   ei (`GroupKey`) și primește aceeași parte. Aceeași poză salvată din nou în alt format, la
   altă calitate sau la altă mărime nu ajunge astfel și în antrenare, și în test.
   Un grup primește cel mult 8 imagini; a noua imagine asemănătoare începe un grup nou.
   Motivul: poze cu piese identice, în aceeași poziție, pot arăta toate la fel pentru
   amprentă, iar fără limită ar urma toate prima imagine în aceeași parte și cealaltă parte
   ar rămâne goală.
2. Altfel imaginea începe un grup nou. Pentru eticheta ei (`ok` / `defect`) se calculează
   deficitul `d = p × (total + 1) − test`, unde `p` este `TestPercent / 100`. `d ≥ 1` → test;
   `d ≤ 0` → antrenare; altfel test dacă `u < d`, unde `u ∈ [0, 1)` vine din primii 8 octeți
   ai SHA-256 al fișierului. Alegerea depinde doar de conținut și de ce există deja, deci
   este reproductibilă, iar numărul de imagini de test rămâne la cel mult o imagine distanță
   de `p × total`, pe fiecare etichetă.

Limite cunoscute. Amprenta nu poate deosebi două cadre luate una după alta ale aceleiași piese
de două piese care arată identic; de aceea „aproape-duplicat” înseamnă aici „aceeași poză
salvată altfel”, iar mai mult de 8 astfel de copii se pot împărți între părți. Evaluarea
datasetului (Pasul 5) caută duplicatele separat. Partea se decide în aplicație, pe baza listei citite la începutul
importului. Doi administratori care importă în același proiect în același moment pot abate
proporția cu câteva imagini; regulile din bază (grup, feedback, `Split` nemodificabil) rămân
respectate.
