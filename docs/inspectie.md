# Inspecția și istoricul (Pasul 7)

Contractul pasului: ce face aplicația, ce păstrează baza de date (migrarea 007), unde stau
fișierele. Partea de server este în `docs/api.md`, „Inferența (Pasul 7)”.

## Decizii

| Decizie | Motiv |
|---|---|
| Inspecția folosește doar modelul **Champion** al proiectului. Baza refuză un rezultat dat de alt model (starea 4) | Un Challenger nepromovat nu decide nimic pe linie |
| **Aplicația** face copia de lucru 512×512 a fiecărei poze (`ImageProcessor.TryPrepare`, cu zona de interes a proiectului), exact ca la import; serverul primește doar copii de lucru PNG de 512×512 | Modelul trebuie să vadă aceeași geometrie ca la antrenare; o a doua implementare, în Python, a orientării EXIF, a decupării și a completării s-ar putea abate |
| Copia de lucru, pentru o poză din folder ca și pentru un cadru de cameră, este trimisă serverului în cerere, din memorie (corp PNG); abia după predicție aplicația o scrie pe disc, pentru istoric (la folder imediat, la cameră doar la „Record”). Forma cu cale a endpoint-ului `predict` există în server, dar aplicația nu o folosește | Serverul nu citește nimic din folderele utilizatorului, iar cadrele de previzualizare nu se păstrează |
| Zona de interes a unui proiect nu se mai poate schimba cât proiectul are imagini **sau modele** (`usp_Projects_SetRoi`, migrarea 007, starea 5) | Inspecția taie pozele cu zona curentă; un model antrenat cu altă zonă ar primi altă geometrie decât a învățat |
| **Folder:** fiecare fișier este inspectat și înregistrat în istoric o singură dată pe rulare. **Cameră:** verdictul este calculat continuu pe cel mai nou cadru și doar afișat; în istoric ajunge un cadru la apăsarea butonului „Record” (cu rezultatul deja afișat, fără o a doua inferență) și, dacă utilizatorul a ales un interval în secunde (1–3600; 0, valoarea implicită, înseamnă doar cu butonul), câte un cadru de fiecare dată când intervalul a trecut (cerut de utilizator pe 2026-12-05). Intervalul se păstrează pe proiect, în baza de date (migrarea 008, cerut de utilizator pe 2026-12-05) | Fără un semnal de la linie, înregistrarea fiecărui cadru ar scrie zeci de rânduri și de fișiere pe secundă pentru aceeași piesă |
| Se păstrează cele mai noi **10 000** de inspecții pe proiect; cele mai vechi sunt șterse la înregistrarea uneia noi, iar aplicația le șterge fișierele | O copie de lucru are câteva sute de KB; fără limită discul s-ar umple. Pentru păstrare îndelungată există exportul CSV |
| O sesiune de inspecție pe server și un job (antrenare, evaluare) nu există în același timp, în ambele sensuri (`409 gpu_busy`) | Un singur lucru pe placa video (8 GB) |
| O antrenare cerută cât aplicația are o sesiune de inspecție deschisă (sau în curs de deschidere) este refuzată de aplicație înainte de a scrie ceva (`InspectionActivity`, `TrainingStatus.InspectionRunning`); refuzul serverului rămâne ca plasă de siguranță, pentru o inspecție deschisă exact între întrebare și pornirea jobului (atunci rularea rămâne înregistrată ca eșuată) (cerut de utilizator pe 2026-12-05) | Serverul refuză jobul abia după ce rularea a fost înregistrată în bază, deci rămânea o rulare eșuată în istoric |
| Pe un calculator rulează o singură copie a aplicației (`SingleInstance`, un obiect de sistem cu nume, valabil pentru toate conturile Windows); a doua copie afișează un mesaj și se închide. Limită acceptată: un alt cont Windows de pe același calculator, care ține aplicația pornită (sau care creează dinadins obiectul), împiedică pornirea ei pentru ceilalți până se deconectează. `Ui:AllowMultipleInstances` (implicit `false`) o permite doar pentru probe (cerut de utilizator pe 2026-12-05) | Fiecare copie și-ar porni propriul server ML pe aceeași placă video, iar excluderea dintre inspecție și joburi ține doar în interiorul unui server |
| Sesiunea de pe server există doar cât o inspecție este **în curs** (o rulare pe folder sau camera pornită); la sfârșit este închisă | Altfel o pagină uitată deschisă ar bloca antrenarea |
| O inspecție în curs contează ca activitate: fereastra **nu** se blochează singură cât rulează | Un ecran blocat ar ascunde verdictele; operatorul nu atinge tastatura cât urmărește linia |
| Părăsirea paginii Inspection oprește camera; o rulare pe folder continuă | Camera nu are rost fără ecran; un lot lung nu trebuie păzit |
| Operatorul vede toate proiectele nearhivate și tot istoricul | Sunt datele liniei pe care lucrează; nu poate schimba nimic din ele |
| Când sesiunea utilizatorului se încheie, inspecția se oprește (ca orice altă pagină) | Un rezultat se înregistrează în numele unui utilizator autentificat |

## Fișiere pe disc

Sub rădăcina de date, lângă celelalte foldere ale proiectului (`docs/dataset.md`):

| Cale | Conținut |
|---|---|
| `projects/<cheie proiect>/inspections/<cheie imagine>.png` | Copia de lucru inspectată (PNG, 512×512, RGB) |
| `projects/<cheie proiect>/inspections/<cheie imagine>.mask.png` | Harta de defecte prezisă: PNG cu un canal, 512×512, valoarea = `ClassIndex` (0 fond). Există doar când harta are cel puțin un pixel de defect (`HasMask = 1`) |

La citire (istoric, rezultatele de pe pagina Inspection) un fișier este verificat înainte de
orice decodor: cel mult 8 MiB (4 MiB pentru hartă), semnătura PNG și antetul IHDR de 512×512
cu 8 biți (`StoredPng.IsWorkSized`); orice altceva este tratat ca un fișier lipsă („imaginea nu
este disponibilă”). Decodarea se face pe un fir de fundal.

Cheile sunt GUID-uri alese de aplicație, scrise cu 32 de cifre hexazecimale. Ordinea: fișierele
întâi, apoi rândul; dacă rândul nu poate fi scris (orice stare în afară de 0), aplicația șterge
fișierele. Baza păstrează chei, niciodată căi.

## Baza de date (migrările `007_inspections.sql` și `008_inspection_auto_record.sql`)

`SchemaInfo.ExpectedVersion` este 8: migrarea 007 aduce tot ce este descris mai jos, iar 008
adaugă doar intervalul de înregistrare automată al proiectului (secțiunea „Migrarea 008”).

### Tabelul `dbo.Inspections`

| Coloană | Tip | Reguli |
|---|---|---|
| `InspectionId` | `bigint IDENTITY` | cheie primară |
| `ProjectId` | `int` | FK `Projects` |
| `ImageKey` | `uniqueidentifier` | unic, diferit de GUID-ul gol |
| `HasMask` | `bit` | `HasMask = 1` exact când `DefectPixels > 0` |
| `Source` | `tinyint` | 1 = folder, 2 = cameră |
| `OriginalName` | `nvarchar(260) NULL` | numele fișierului (fără folder: fără `\` și `/`), text valid (`internal.ufn_IsValidText`); obligatoriu la folder, `NULL` la cameră |
| `ModelKey`, `ModelVersion` | `uniqueidentifier`, `int` | **copiate de bază** din Champion-ul proiectului; fără FK (istoricul rămâne după ștergerea modelului) |
| `IsDefect` | `bit` | `IsDefect = 1` exact când `DefectProbability >= Threshold` |
| `DefectProbability`, `Threshold` | `float` | între 0 și 1 |
| `DefectTypeId` | `int NULL` | FK `(DefectTypeId, ProjectId)` către `DefectTypes` (tipul este al aceluiași proiect; migrarea adaugă pentru asta `UQ_DefectTypes_Id_Project`); nenul **exact** când `IsDefect = 1` și `DefectPixels > 0` (tipul prezis al zonei marcate); `NULL` la OK și la un DEFECT fără pixeli marcați |
| `PatchcoreScore` | `float` | ≥ 0 |
| `SegformerScore`, `UnetppScore` | `float` | între 0 și 1 |
| `DefectPixels` | `int` | 0 – 262 144 |
| `InferenceMs` | `int` | 0 – 600 000 (timpul de calcul raportat de server) |
| `UserId` | `int` | FK `Users`: utilizatorul sesiunii, pus de bază |
| `CreatedAt` | `datetime2(3)` | pus de bază (UTC) |

Index pentru listă și pentru curățenie: `(ProjectId, InspectionId DESC)`.

### Proceduri (schema `app`)

Toate cer o sesiune validă a **oricărui** utilizator activ (Admin sau Operator); rolul și
utilizatorul sunt citite de bază din sesiune. Token-ul este transformat în hash în primele
instrucțiuni ale fiecărei proceduri și nu apare în nicio interogare. Fiecare procedură întoarce
întâi un rând `Status`: 0 = reușit, 1 = neautorizat (sesiune lipsă, revocată, expirată sau
inactivă, ori cont dezactivat), iar celelalte stări sunt cele descrise mai jos; o stare diferită
de 0 nu întoarce rânduri de date și nu schimbă nimic.

**`usp_Inspection_Projects_List @Token, @IncludeArchived bit`** — proiectele, în ordinea
numelui: `ProjectId`, `StorageKey`, `Name`, `IsArchived`, zona de interes (`RoiX`, `RoiY`,
`RoiWidth`, `RoiHeight`), `AutoRecordSeconds` (din 008), `ChampionVersion` (`NULL` fără
Champion), `ChampionCreatedAt`. Starea 2 = `@IncludeArchived` este `NULL`. Textul curent al
procedurii este în `008_inspection_auto_record.sql`.

**`usp_Inspection_Champion_Get @Token, @ProjectId`** — stări: 2 = proiect inexistent,
arhivat sau `@ProjectId` `NULL`, 3 = proiectul nu are Champion. Primul set de rânduri (un rând): `ModelKey`,
`Version`, cele patru `…Sha256` și `…Size`, `EngineVersion`, `CreatedAt`. Al doilea set: toate
tipurile de defecte ale proiectului (`DefectTypeId`, `ClassIndex`, `Name`, `IsActive`), în
ordinea `ClassIndex`.

**`usp_Inspections_Add`** — parametri: `@Token`, `@ProjectId`, `@ImageKey`, `@HasMask`,
`@Source`, `@OriginalName`, `@ModelKey`, `@IsDefect`, `@DefectProbability`, `@Threshold`,
`@DefectClassIndex tinyint NULL`, `@PatchcoreScore`, `@SegformerScore`, `@UnetppScore`,
`@DefectPixels`, `@InferenceMs`. Fără parametri de ieșire: rândul de stare are coloanele
`Status`, `InspectionId`, `CreatedAt` (ultimele două `NULL` când starea nu este 0).

| Stare | Când |
|---|---|
| 0 | Înregistrat. Al doilea set de rânduri: `ImageKey`, `HasMask` ale inspecțiilor șterse de limita de 10 000 (de obicei niciunul) |
| 2 | Valori invalide: orice regulă din tabel sau `NULL` într-un parametru obligatoriu; `@DefectClassIndex` lipsă la un DEFECT cu pixeli marcați, dat la un verdict OK sau la zero pixeli, 0, ori care nu este un tip al proiectului. Un număr nefinit nu poate fi trimis (`float` nu are NaN): depozitul răspunde 2 fără să apeleze baza |
| 3 | Proiect inexistent sau arhivat |
| 4 | `@ModelKey` nu este Champion-ul de acum al proiectului |
| 5 | `@ImageKey` există deja: nu se scrie nimic (o inspecție se înregistrează o singură dată) |

Ordinea verificărilor: sesiunea (1), apoi valorile (2), fără nicio blocare; apoi, în tranzacție,
sub blocarea rândului proiectului: sesiunea din nou (1), proiectul (3), cheia imaginii (5),
Champion-ul (4) și, la sfârșit, tipul lui `@DefectClassIndex` (2).

Verificările, înregistrarea și curățenia sunt într-o singură tranzacție; două apeluri simultane
cu aceeași cheie dau un 0 și un 5, niciodată două rânduri și niciodată o eroare (în același
proiect le serializează blocarea proiectului; în două proiecte, al doilea primește eroarea
indexului unic, pe care procedura o întoarce ca 5). Ordinea blocărilor (antetul migrării):
rândul proiectului întâi, ca `usp_TrainingRuns_Complete` și `usp_Models_SetChampion`, deci un
Add și o schimbare de Champion a aceluiași proiect se succedă, iar rândul scris numește
modelul care era Champion la commit.

**`usp_Inspections_List`** — parametri: `@Token`, `@ProjectId int NULL`, `@IsDefect bit NULL`,
`@Source tinyint NULL`, `@FromUtc datetime2(3) NULL` (inclusiv), `@ToUtc datetime2(3) NULL`
(exclusiv), `@BeforeId bigint NULL`, `@Take int` (1 – 500). Starea 2 = `@Take` `NULL` sau în
afara 1 – 500, `@ProjectId < 1`, `@Source` alt număr decât 1 sau 2, `@FromUtc > @ToUtc`,
`@BeforeId < 1`. Un proiect inexistent dă 0 și nicio linie.
Rândurile, de la cea mai nouă (`InspectionId` descrescător, doar cele cu `InspectionId <
@BeforeId` când este dat): toate coloanele tabelului, plus `ProjectName`, `StorageKey`,
`Username`, `DefectTypeName`, `DefectClassIndex`. Include și proiectele arhivate. Lista
citește `dbo.Inspections` cu `READPAST` și în două instrucțiuni, deci nu așteaptă niciodată un
Add în curs: un rând încă necomis (sau pe care curățenia îl șterge chiar atunci) lipsește din
pagină și apare la următoarea listă; `CreatedAt` crește cu `InspectionId` în același proiect.
Prin urmare, o pagină de istoric sau un export CSV poate lipsi un rând care este scris chiar în
acel moment; o listă sau un export nou îl include.

### Migrarea 008: intervalul de înregistrare automată, pe proiect

- `dbo.Projects.AutoRecordSeconds` (`int`, `NOT NULL`, implicit 0, `CK_Projects_AutoRecordSeconds`:
  între 0 și 3600): câte secunde trec între două rezultate pe care o inspecție cu camera le
  înregistrează singură; 0 = doar cu butonul. Proiectele existente primesc 0, adică exact
  comportamentul de dinainte.
- `usp_Inspection_Projects_List` întoarce și coloana (procedura este rescrisă integral).
- **`usp_Inspection_AutoRecord_Set @Token, @ProjectId, @Seconds`** — stări: 1 = fără sesiune
  validă, 2 = `@ProjectId` sau `@Seconds` `NULL` ori `@Seconds` în afara 0 – 3600, 3 = proiect
  inexistent sau arhivat. Ordinea verificărilor: sesiunea, intervalul, proiectul. Aceeași
  valoare scrisă din nou este 0, nu o eroare.

Cine are voie: **orice utilizator activ, Admin sau Operator**, ca la celelalte proceduri de
inspecție. Intervalul este o setare a inspecției, aleasă de cel care inspectează; este singura
coloană din `dbo.Projects` pe care o poate schimba un Operator și doar prin această procedură,
care verifică ea sesiunea și limitele. Procedura este o singură instrucțiune pe un singur rând,
după cheia primară, deci nu ține niciun blocaj cât așteaptă altul. `UpdatedAt` nu se schimbă
(el spune când s-au schimbat proiectul sau setările datasetului), iar ștampila datasetului nu
depinde de această coloană: schimbarea intervalului nu cere o evaluare nouă și nu atinge
modelele.

De știut: nu se ține minte cine a schimbat ultima dată intervalul, iar valoarea aleasă de un
utilizator devine valoarea proiectului pentru toți. Cu intervalul de 1 secundă o cameră scrie
3 600 de inspecții pe oră, deci cele 10 000 păstrate pe proiect acoperă mai puțin de trei ore;
creșterea tabelului rămâne limitată de aceeași regulă de păstrare.

## Aplicația (`Licenta.Core/Inspection`)

- **`IInspectionRepository`** (`Data/`): câte o metodă per procedură; fiecare rând primit este
  verificat din nou (aceleași reguli ca în tabel), ca în celelalte depozite.
- **`IInspectionService`**:
  - lista proiectelor și Champion-ul unui proiect;
  - `OpenAsync(project)` → `IInspectionSession`: citește Champion-ul din bază, ia un „motiv”
    de la `IMlServerHost` (serverul nu se oprește cât sesiunea este deschisă) și deschide
    sesiunea pe server cu folderul și hash-urile modelului. `DisposeAsync` o închide.
  - `IInspectionSession.InspectFileAsync(path)`: citește fișierul (aceleași limite ca la
    import), face copia de lucru, cere predicția cu imaginea în cerere (`PredictImageAsync`, din
    memorie: aceeași cale ca la cameră, fără a citi fișierul a doua oară), apoi scrie pe disc
    copia de lucru și masca și înregistrează rândul. Un fișier care nu poate fi folosit întoarce un
    rezultat „sărit”, cu motivul; nu aruncă și nu oprește lotul. O eroare a discului (copia de
    lucru sau masca nu pot fi scrise) oprește lotul cu starea `StorageFailed`: următoarele
    fișiere ar da aceeași eroare.
  - `IInspectionSession.PreviewAsync(frame)`: copia de lucru a cadrului, predicție cu imaginea
    în cerere; nimic pe disc, nimic în bază.
  - `IInspectionSession.RecordAsync(preview)`: scrie copia de lucru și masca previzualizării
    și înregistrează rândul (sursa 2).
  - Starea 4 la înregistrare (Champion schimbat între timp): sesiunea citește noul Champion,
    redeschide sesiunea de pe server, repetă predicția aceleiași copii de lucru și înregistrarea,
    o singură dată. `session_not_found` de la server (serverul a repornit): sesiunea este
    redeschisă și predicția repetată, o singură dată.
  - istoricul (`ListHistoryAsync`, pagini de 200), poza și masca unei inspecții, exportul CSV.
- **Răspunsul serverului este verificat** înainte de a fi folosit: probabilitate și prag între
  0 și 1, verdict egal cu `probabilitate >= prag`, tipul de defect printre tipurile
  proiectului, masca decodată de 512×512 cu valori doar dintre `ClassIndex`-urile proiectului
  și cu numărul de pixeli nenuli egal cu `defect_pixels`.
- **Rulare pe folder:** fișierele de pe primul nivel al folderului, cu extensiile acceptate la
  import, în ordinea numelui, cel mult 5000; progres după fiecare fișier; anularea păstrează ce
  s-a înregistrat.
- **Cameră:** un singur cadru în lucru; cât durează predicția, cadrele noi sunt aruncate și
  este luat doar cel mai nou (`ICameraSession.GetLatestFrame`, cu același tampon refolosit).
  Cadrul devine copie de lucru direct în memorie (`ImageProcessor.TryPrepareFrame`), fără
  codare și decodare PNG a cadrului întreg.
- **Ce cameră:** una locală (USB, după număr) sau camera de rețea a stației (RTSP, setată de
  un Admin în Settings), la alegerea utilizatorului; o cameră care se oprește singură încheie
  rularea cu un mesaj, iar cât fluxul de rețea este redeschis pagina spune că imaginea este
  ultima primită și nu calculează nimic pe ea. Contractul este în `docs/camera-retea.md`.
- **Masca primită** este decodată o singură dată, într-un tampon împrumutat de 262 144 de
  octeți (`MaskCodec.TryDecodeInto`), fără alocări pe cadru.
- **Fereastra nu se blochează cât rulează o inspecție** (`IUserActivity.HoldActive()`,
  implementat de `ShellViewModel`: cât există o reținere, `LockIfIdle` nu blochează; la
  eliberare timpul de inactivitate pornește din acel moment) și calculatorul nu adoarme
  (`ISystemAwake`). Dialogul de salvare al exportului este `ISaveFilePicker`.
- **Export CSV** (`InspectionCsv`): UTF-8 cu BOM, separator `,`, RFC 4180, numere și date în
  format invariant (ISO 8601 UTC), antet în engleză. O celulă de text care începe cu `=`, `+`,
  `-`, `@`, tab sau CR primește un apostrof în față (formule în Excel). Exportă rândurile
  filtrului curent, cel mult 100 000, citite pagină cu pagină; fișierul este ales de utilizator
  printr-un dialog de salvare și este scris întâi sub un nume temporar.

## Paginile

**Inspection** (Admin și Operator): proiectul (o inspecție pornește doar pe un proiect cu
Champion), sursa (folder sau cameră), Start / Stop, „Record” (doar la cameră, doar cu un rezultat afișat), intervalul
de înregistrare automată (doar la cameră; se alege înainte de pornire). **Intervalul se
păstrează pe proiect:** la alegerea unui proiect câmpul arată valoarea păstrată a acelui
proiect, iar la pornirea unei inspecții cu camera valoarea din câmp este întâi scrisă în
baza de date (`IInspectionService.SetAutoRecordAsync`) și abia apoi se deschide sesiunea; dacă
nu poate fi scrisă, inspecția nu pornește și pagina arată motivul. Se scrie de fiecare dată, și
când valoarea este cea cu care a venit lista: între timp alt calculator ar fi putut păstra alta,
iar inspecția trebuie să ruleze cu valoarea pe care o are proiectul (ultima pornire câștigă).
Valoarea rămâne scrisă și dacă sesiunea nu se mai poate deschide după aceea (de exemplu placa
grafică este ocupată de o antrenare). O inspecție pe folder nu scrie nimic. O valoare tastată și încă nescrisă rămâne în câmp cât proiectul rămâne ales, și
după ce lista de proiecte este recitită; se pierde la schimbarea proiectului sau la ieșirea din
cont. Valoarea păstrată este aceeași pentru toți utilizatorii și pe toate calculatoarele; o
schimbare făcută de pe alt calculator se vede la următoarea deschidere a paginii. Intervalul se numără de la ultimul rezultat înregistrat, de buton sau automat. O
înregistrare automată care eșuează din cauza discului sau a bazei oprește inspecția, cu mesajul
ei, ca să nu se repete la fiecare interval; un rezultat pe care baza nu îl primește este doar
semnalat. Pentru
rezultatul curent: poza cu harta de defecte desenată peste ea (culorile din `DefectPalette`,
cu un comutator pentru ascunderea ei), verdictul OK / DEFECT, tipul defectului, probabilitatea
și pragul, scorurile celor trei modele, timpul de răspuns (calculul pe server și totalul văzut
de aplicație), versiunea modelului. La folder: progres, numărul de poze OK, cu defect și sărite,
lista rezultatelor rulării (clic pe un rând îl arată; lista păstrează cele mai noi 500 de
rezultate, iar rândul ales rămâne în ea cât este ales, vezi `docs/feedback.md`). Mesaje distincte pentru: proiect fără
Champion, placa video ocupată (o antrenare sau o evaluare rulează), model care nu poate fi
încărcat, server indisponibil, cameră indisponibilă.

**Camera fără model** (cerut de utilizator pe 2026-12-14): cu sursa „cameră”, Start merge și
pentru un proiect fără Champion (sau fără proiect ales). Pagina arată atunci doar imaginea
live a camerei, cu un mesaj care spune că nu se inspectează nimic: nu se deschide nicio
sesiune pe serverul ML, nu se trimite nicio poză și nu se înregistrează nimic. Previzualizarea
ține ecranul treaz și fereastra activă, ca o inspecție, și se oprește la Stop, la ieșirea din
pagină sau când camera se pierde (cu mesajul camerei).

**Proiectul ales** (cerut de utilizator pe 2026-12-14): proiectul cu care utilizatorul a lucrat
ultima dată se păstrează pe calculator (`station/last-project-{UserId}.txt` sub rădăcina de
date, doar numărul proiectului) și este ales din nou la deschiderea paginilor Dataset,
Training și Inspection, și după repornirea aplicației. Dreptul de a-l deschide îl decide în
continuare baza de date, la citirea listei. Pagina de start (Home) arată proiectele
utilizatorului cu butoanele Inspect și, pentru Admin, Training, care deschid pagina pe proiect.

**History** (Admin și Operator): filtre (proiect, verdict, sursă, interval de date), lista cu
„Load more”, detaliul rândului ales (poza cu harta, toate valorile), „Export CSV”.
