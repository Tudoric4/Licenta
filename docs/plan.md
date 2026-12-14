# Planul proiectului, pas cu pas

Acest fișier este specificația fiecărui pas. Este scris astfel încât o conversație nouă, care
nu știe nimic despre proiect, să poată executa „fă pasul N” doar citind:
`CLAUDE.md` → `memory.md` → secțiunea pasului de aici → skill-ul `harta-proiect`.

Starea pașilor (făcut / nefăcut) **nu** stă aici, ci în `memory.md`. Dacă în timpul unui pas
se ia o decizie diferită de ce scrie aici, se corectează și acest fișier în același commit.

## Arhitectura, pe scurt

```
Licenta.slnx
├─ Licenta/            aplicația WPF (net10.0-windows): ferestre, pagini, resurse, pornire
├─ Licenta.Core/       bibliotecă fără WPF (net10.0): servicii, view-model-uri, acces la date
├─ Licenta.Tests/      teste xUnit (net10.0): rulează și pe Linux
├─ ml/                 serverul Python (pachetul licenta_ml): API, dataset, antrenare, inferență
├─ db/                 scripturi SQL versionate + scripturi de instalare
├─ tools/              unelte pentru verificare în mediul cloud
└─ docs/               plan, schemă, contract API, ghiduri
```

Decizii care se aplică la toți pașii:

- **Tot ce nu depinde de WPF stă în `Licenta.Core`**, inclusiv view-model-urile. Motivul:
  testele pot rula pe Linux doar pentru cod care nu are nevoie de Windows.
- **Acces la date: `Microsoft.Data.SqlClient` + proceduri stocate, fără ORM.** Aplicația are
  doar drept de EXECUTE pe schema `app`; nu are drepturi directe pe tabele. Baza de date nu
  are încredere în client: operațiile cu drepturi cer token-ul de sesiune, iar rolul este
  citit de baza de date din sesiune (vezi `docs/auth.md`).
- **Versiunile pachetelor NuGet sunt fixate într-un singur loc**, `Directory.Packages.props`.
  Opțiunile comune de compilare (avertismente tratate ca erori, analizoare, verificarea
  vulnerabilităților la build) sunt în `Directory.Build.props`.
- **Scripturile SQL sunt migrări numerotate** (`db/migrations/001_….sql`, `002_….sql`).
  Fiecare pas adaugă doar tabelele de care are nevoie. Tabela `dbo.SchemaVersion` ține
  evidența; aplicația refuză să pornească dacă versiunea bazei de date nu se potrivește.
- **Imaginile și modelele stau pe disc, metadatele în SQL.** Rădăcina datelor este
  configurabilă, cu un folder per proiect. Datele sunt ale unui singur cont Windows, deci
  valoarea implicită este `%LOCALAPPDATA%\Licenta\data` (decis pe 2026-11-30, aplicat la
  Pasul 4). Baza de date păstrează chei, nu căi; calea se construiește în aplicație
  (`docs/dataset.md`).
- **Aplicația vorbește cu serverul Python prin HTTP pe `127.0.0.1`**, pe un port ales de
  server la fiecare pornire, cu token trimis procesului prin variabilă de mediu, nu prin linia
  de comandă.
- **Serverul ML pornește la cerere** (antrenare, evaluare, inspecție) și se oprește singur după
  o perioadă fără activitate și la ieșirea din aplicație (detalii la Pasul 3).
- **Contractul API se scrie înaintea codului** (`docs/api.md`); modelele pydantic din Python
  și DTO-urile din C# se scriu după el.
- **Un singur job pe GPU la un moment dat** (8 GB VRAM): antrenarea și inspecția live nu
  rulează simultan.
- **Configurare:** `Licenta/appsettings.json` (în repo, fără secrete) plus
  `appsettings.Local.json` (ignorat de git) pentru valorile de pe calculatorul local.
- **Log:** fișiere rotative în `%LOCALAPPDATA%\Licenta\logs`, fără parole, hash-uri, token-uri.

## Cum se împarte munca între modele

| Model | Ce primește |
|---|---|
| Sesiunea principală | Proiectarea pasului, împărțirea în task-uri, integrarea, verificarea finală |
| Opus | Contracte și interfețe, logica de securitate, pipeline-ul ML, review-ul independent de la final |
| Sonnet | Implementarea modulelor deja specificate, pe fișiere care nu se suprapun |
| Haiku | Cod repetitiv, resurse de limbă, documentație, căutări |

Review-ul independent primește codul, nu concluziile. Constatările lui se verifică în cod
înainte de a fi reparate sau raportate.

## Ce se poate verifica și unde

| Verificare | Mediul cloud (Linux) | Calculatorul utilizatorului (Windows) |
|---|---|---|
| Compilare .NET | da | da |
| Teste `Licenta.Core` | da | da |
| Scripturi SQL și proceduri, pe SQL Server Express real | da, în container (`tools/test-sql.sh`) | da, pe LocalDB (`tools/test-sql.ps1`) |
| Autentificare Windows la SQL Server | nu | da |
| Pornirea interfeței WPF | nu | da |
| Teste Python pe CPU, cu date mici | da | da |
| Antrenare reală pe GPU, cameră live | nu | da |
| Randarea diagramelor Mermaid | da (`tools/check-mermaid`) | — |

Ce nu se poate verifica în mediul în care se lucrează se trece în `memory.md` la „de
verificat pe Windows”, cu comenzile exacte.

---

## Pasul 0 — Fundația

Făcut. Vezi `memory.md`.

---

## Pasul 1 — Bază de date, autentificare, roluri

**Scop.** Login sigur și corect, cu rolurile Admin și Operator, pe o bază de date creată din
scripturi aflate în repo. Se repară toate cele 11 probleme din review-ul din `memory.md`.

**Baza de date existentă.** Utilizatorul a autorizat pe 2026-11-29 ștergerea și recrearea
bazei `LicentaDb` de pe calculatorul lui (conținea doar tabela `Users`, iar scriptul ei s-a
pierdut). Autorizarea acoperă doar acest pas. După ce baza conține date reale, nu se mai
șterge fără o confirmare nouă.

**Livrabile.**

- `docs/auth.md`: proiectarea și contractul autentificării.
- `db/migrations/001_auth.sql`: tabelele de autentificare, sesiuni și jurnal, schema `app` cu
  procedurile apelabile de client, schema `internal` cu cele ajutătoare, rolul `licenta_app`
  cu EXECUTE pe schema `app` și nimic altceva.
- `db/setup.ps1`: creează baza și aplică migrările lipsă. Cu `-Reset` șterge întâi baza
  existentă; cere confirmare tastată.
- `db/tools/unlock-user.sql`: deblocare de urgență, rulată manual de administratorul bazei.
- Proiectele `Licenta.Core` și `Licenta.Tests`, adăugate în `Licenta.slnx`.
- `AuthService` mutat în `Licenta.Core`, rescris peste procedurile stocate.
- `Licenta/appsettings.json` și încărcarea configurării.
- Fereastră „Creare administrator” la prima pornire, când nu există niciun cont.
- Baza resurselor de limbă (`Licenta/Resources/Strings.resx` și `Strings.ro.resx`), ca
  niciun text nou să nu fie scris direct în cod. Schimbarea limbii din interfață rămâne la
  Pasul 2.
- Sesiunea utilizatorului (`ISessionContext`): cine este autentificat și ce rol are.
- Log în fișier și tratarea globală a excepțiilor.

**Proiectarea autentificării.** Descrisă complet în `docs/auth.md`, care este și contractul
dintre partea SQL și partea C#. Pe scurt:

- Baza de date nu are încredere în client: ea verifică parola, ea emite sesiunea și tot ea
  citește rolul din sesiune pentru operațiile de Admin. Clientul nu primește niciodată
  hash-ul parolei.
- Clientul calculează `proof = BCrypt(parolă, salt)` (mod „enhanced”, cost 12), pe fir de
  fundal. Baza de date păstrează saltul și `SHA2_256(proof)` și face comparația.
- Două proceduri pentru login: `app.usp_Auth_Begin` **numără încercarea înainte de
  verificare** și întoarce saltul; `app.usp_Auth_Complete` verifică și emite token-ul de
  sesiune. Numărarea înainte de verificare închide ocolirea limitei prin cereri paralele.
- Limita se ține pe numele tastat, indiferent dacă există contul, iar pentru un nume
  inexistent se întoarce un salt fals, dar stabil. Astfel nu se poate afla ce conturi există.
- După 5 încercări: pauză de 1 minut, care se dublează până la 15 minute. Încercările expiră
  după 15 minute. Nu există blocare definitivă, dar cine repetă încercările poate ține un cont
  în pauză; ieșirea este deblocarea de către administratorul bazei de date (acum) sau de către
  un Admin din aplicație (Pasul 2).
- Dovada parolei și token-urile de sesiune nu apar în nicio interogare, ca SQL Server să nu le
  rețină în planurile de execuție; un test verifică asta.
- Jurnalul primește rânduri doar pentru evenimente legate de un cont existent sau de o sesiune
  validă, ca să nu poată fi umplut de oricine poate apela procedurile.
- Roluri: enum `Role { Admin, Operator }` și constrângere CHECK în tabel. Fără rol implicit.
- Nume de utilizator: 3–50 caractere din `A-Z a-z 0-9 . _ -`, respins dacă e mai lung (nu
  tăiat). După login se folosește numele din baza de date, nu cel tastat.
- Parolă: minim 10 caractere, maxim 128, diferită de numele de utilizator (regulă aplicată
  de client, pentru că baza de date nu vede parola).
- Crearea de conturi: doar cu o sesiune de Admin, verificată în procedură. Excepție: primul
  Admin, creat de `app.usp_Users_CreateFirstAdmin`, care reușește doar dacă tabela este goală.
- Mesajele către utilizator sunt generice; detaliul excepției merge doar în log.
- Conexiune: `Encrypt=True`. `TrustServerCertificate=True` doar pentru SQL Express local.
- `db/setup.ps1` folosește clasele .NET din PowerShell, fără `sqlcmd`.

Limită de spus cinstit utilizatorului: pe calculatorul de dezvoltare contul lui Windows este
administrator al SQL Server, deci restricția „doar EXECUTE” îl oprește pe un operator, nu pe
el. Modelul se verifică în teste cu un cont de SQL fără drepturi.

**Teste.**

- Unitare: reguli de nume și parolă, calculul pauzei, maparea rezultatelor.
- De integrare, pe SQL Server din container: login reușit, parolă greșită, cont inexistent,
  blocare după 5 greșeli, expirarea greșelilor, 20 de încercări în paralel nu depășesc limita,
  primul Admin se poate crea o singură dată, un cont cu rolul `licenta_app` nu poate face
  SELECT sau UPDATE direct pe `dbo.Users`.

**Gata când.** Build fără avertismente; toate testele trec în container; review independent
fără constatări rămase; nicio problemă din cele 11 nu mai este prezentă.

**De verificat pe Windows.** `db/setup.ps1 -Reset`, pornirea aplicației, crearea primului
Admin, login corect și greșit, măsurarea timpului de login.

---

## Pasul 2 — Scheletul interfeței

**Scop.** Fereastra principală cu navigare, pagini goale pentru toate zonele, roluri aplicate,
două limbi.

**Livrabile.**

- Pachete: `WPF-UI`, `CommunityToolkit.Mvvm`, `Microsoft.Extensions.Hosting` (injectare de
  dependențe). Versiuni fixate.
- `Licenta/Views/`: Login (refăcut în stilul nou), Shell cu meniu lateral, Dashboard,
  Projects, Dataset, Training, Inspection, History, Users, Settings.
- `Licenta.Core/ViewModels/`: câte un view-model per pagină, fără tipuri WPF.
- Navigare pe roluri: Operator vede Dashboard, Inspection, History, Settings. Admin vede tot.
  Regula stă într-un singur loc (`NavigationPolicy`) și este testată.
- Limbă: `Licenta/Resources/Strings.resx` (engleză) și `Strings.ro.resx`. Schimbarea din
  Settings se aplică fără repornire și se păstrează per utilizator.
- Pagina Users (doar Admin): listă, creare cont, dezactivare, resetare parolă, deblocare.
- Logout și blocare automată după inactivitate (implicit 15 minute, configurabil).
- Temă deschisă / închisă.
- Toate textele din Pasul 1 scrise în cod se mută în resurse.

**Cum s-a făcut** (precizări față de lista de mai sus, stabilite la execuție):

- Pagina Users are nevoie de proceduri noi, deci de migrarea `002_users_admin.sql`; contractul
  este în `docs/auth.md`. Un Admin nu își poate dezactiva contul și nu își poate reseta parola
  pe această cale.
- Limba și tema alese se păstrează în baza de date (`dbo.UserPreferences`), deci urmează
  utilizatorul pe orice calculator. Ecranul de login folosește valorile din `appsettings.json`.
- Blocarea ascunde conținutul și cere din nou parola; deblocarea este un login nou pentru
  același cont. Durata se configura între 1 și 60 de minute (`Ui:AutoLockMinutes`); pe
  2026-12-14, la cererea utilizatorului, blocarea la inactivitate a fost scoasă (cu login-ul
  păstrat pe calculator o repornire o ocolea), împreună cu setarea. Cât
  timp nu este blocată, aplicația întreabă serverul o dată pe minut dacă sesiunea mai este
  validă; dacă nu mai este (cont dezactivat, parolă resetată, expirare), revine la login.
- Formularele cu parole (cont nou, resetare) sunt panouri în pagină, nu ferestre separate.

**Teste.** `NavigationPolicy` pe ambele roluri; view-model-urile paginii Users; fiecare cheie
din `Strings.resx` există și în `Strings.ro.resx`.

**Gata când.** Niciun text vizibil nu mai este scris direct în XAML sau C#; build și teste
curate.

**De verificat pe Windows.** Navigarea cu ambele roluri, schimbarea limbii, blocarea la
inactivitate, aspectul general.

---

## Pasul 3 — Serverul Python

**Scop.** Aplicația pornește serverul ML doar când este nevoie de el (antrenare, evaluarea
datasetului, inspecție), îl oprește după o perioadă fără activitate și la ieșire, și verifică
GPU-ul.

**De ce la cerere și nu la pornirea aplicației.** Un proces Python cu PyTorch încărcat ține
câteva sute de MB de RAM; după prima folosire a GPU-ului ține și câteva sute de MB de VRAM, iar
pe laptop placa NVIDIA nu mai poate intra în modul de economie. Când utilizatorul doar se
loghează, gestionează conturi sau se uită în istoric, serverul nu are ce face, deci nu rulează.
Prețul este timpul de pornire (estimat 5–15 s pe Windows, mai mult la prima rulare), ascuns prin
pornirea din timp, de mai jos. Valorile sunt estimări; se măsoară la acest pas.

**Ciclul de viață al serverului.**

- **Oprit** implicit. Logarea, paginile Users, History, Settings și Dashboard nu îl pornesc.
- **Pornire la cerere:** înaintea oricărei operații care are nevoie de el (un job, o sesiune
  de inspecție, verificarea mediului ML din Dashboard). Cererile care sosesc cât timp serverul
  pornește așteaptă aceeași pornire; nu se pornesc două procese.
- **Pornire din timp:** la intrarea pe paginile Training și Inspection (și pe cea de evaluare
  a datasetului, de la Pasul 5) serverul pornește în fundal, cât timp utilizatorul alege
  setările. Interfața nu așteaptă după el.
- **Ținut pornit** cât timp există cel puțin un „motiv”: un job în curs sau o sesiune de
  inspecție deschisă. Fiecare motiv este un obiect eliberabil (`IDisposable`), luat de cine are
  nevoie de server și eliberat când termină, inclusiv la erori și la anulare.
- **Oprire după inactivitate:** când nu mai există niciun motiv, pornește un temporizator de
  `Ml:IdleShutdownMinutes` minute (implicit 10, permis 1–120). Dacă apare un motiv nou înainte
  să expire, temporizatorul se anulează. La expirare: `POST /shutdown`, apoi, dacă procesul nu
  a ieșit în câteva secunde, oprirea forțată a arborelui de procese. Oprirea procesului este
  singura cale sigură de a elibera tot VRAM-ul.
- **Repornire la cădere** doar dacă cineva are nevoie de server în acel moment (există un
  motiv); altfel serverul trece pur și simplu în starea „oprit”. Repornirile au o limită
  (de exemplu 3 în 5 minute), după care starea devine „eroare”, cu detaliul doar în log.
- **Oprire la ieșirea din aplicație**, oricare ar fi starea. Pe Windows procesul este pus
  într-un Job Object, ca serverul să moară și dacă aplicația se închide forțat.
- **Token și port noi la fiecare pornire a procesului**, nu doar la pornirea aplicației.

**Serverul pornește ușor.** Procesul nu încarcă PyTorch și nu atinge CUDA la pornire, ci doar
când rulează primul job sau prima inspecție. `GET /health` și `GET /gpu` nu creează un context
CUDA: informațiile despre placă se citesc prin NVML (biblioteca de monitorizare NVIDIA).

**Livrabile.**

- `docs/api.md`: contractul complet al API-ului pentru pașii 3–8, scris primul.
- `ml/pyproject.toml` cu versiuni fixate; Python 3.11–3.13; `ml/requirements.lock` (serverul
  și testele) și `ml/requirements-torch.lock` (PyTorch cu CUDA), ambele cu hash-uri.
- `ml/licenta_ml/server/`: FastAPI + uvicorn, legat doar pe `127.0.0.1`. Tot codul Python stă
  într-un singur pachet, `licenta_ml`, instalat în mediul virtual; modulele pașilor următori
  sunt subpachete ale lui (`licenta_ml/dataset_quality`, `licenta_ml/models` etc.).
  Endpoint-uri la acest pas: `GET /health`, `GET /gpu` (nume, VRAM total și liber, versiunea
  driverului și CUDA, prin NVML), `POST /shutdown`.
- Autentificare: token aleatoriu de 256 biți generat de aplicație la fiecare pornire a
  procesului, primit de server prin variabilă de mediu, verificat la fiecare cerere cu
  comparație în timp constant. Fără token valid: 401.
- Limite: dimensiune maximă a cererii; validarea oricărei căi primite (rămâne în rădăcina de
  date).
- Sistem de joburi (`POST` pornește, `GET /jobs/{id}` dă progresul, `DELETE` anulează), un
  singur job pe GPU. Folosit de pașii 5, 6 și 8.
- `Licenta.Core/Ml/MlServerHost`: ciclul de viață de mai sus. Stări: oprit, pornește, pornit,
  se oprește, eroare; schimbările de stare sunt anunțate (pentru Dashboard). Ceasul și pornirea
  procesului (`IMlServerLauncher`) sunt injectate, ca temporizatorul și repornirea să poată fi
  testate fără Python și fără așteptare reală.
- `Licenta.Core/Ml/ProcessMlServerLauncher`: pornește procesul, așteaptă `/health` cu timeout,
  oprește tot arborele de procese. **Portul îl alege serverul**, nu aplicația: îl leagă cu
  folosire exclusivă și îl scrie pe ieșirea standard, de unde îl citește aplicația. Dacă
  aplicația ar alege un port liber dinainte, alt proces l-ar putea ocupa până pornește
  serverul și ar primi token-ul la prima cerere.
- `Licenta.Core/Ml/MlClient`: client HTTP tipizat, cu timeout și anulare; cere serverul de la
  `MlServerHost` înaintea fiecărei operații.
- `ml/setup.ps1`: creează mediul virtual și instalează PyTorch cu CUDA.
- Dashboard: starea serverului (oprit / pornește / pornit / eroare) și ultimele informații
  despre GPU, cu un buton „Verifică mediul ML” care pornește serverul, citește `/gpu`, rulează
  jobul `environment_check` (PyTorch instalat? poate folosi placa?) și apoi lasă serverul să
  se oprească singur după inactivitate. Dashboard-ul nu pornește serverul doar pentru că a
  fost deschis.
- `environment_check` este primul tip de job și singurul de la acest pas: prin el se verifică
  rezultatul lui `ml/setup.ps1` și tot prin el sistemul de joburi este folosit cap-coadă.
- `appsettings.json`: `Ml:IdleShutdownMinutes`, `Ml:StartupTimeoutSeconds`, `Ml:ServerDirectory`
  (folderul `ml`, relativ la executabil; valoarea din repo este cea pentru rularea din
  folderul de build) și `Storage:DataRoot` (rădăcina de date, transmisă serverului). Toate
  sunt validate la pornire.

**Teste.** Python: token lipsă sau greșit → 401; cale în afara rădăcinii → respinsă; job
pornit, raportat, anulat; `/health` și `/gpu` nu importă PyTorch. C#: `MlClient` pe un server
fals; pornirea la cerere (două cereri simultane → un singur proces); temporizatorul de
inactivitate (pornește doar fără motive, se anulează la un motiv nou, oprește la expirare);
repornirea doar când există un motiv și limita de reporniri; validarea
`Ml:IdleShutdownMinutes`.

**Gata când.** Testele Python trec pe CPU; build curat; review independent axat pe suprafața
de atac a serverului și pe ciclul de viață (curse între oprire și o cerere nouă).

**De verificat pe Windows.** `ml/setup.ps1`; după login nu rulează niciun proces Python;
„Verifică mediul ML” afișează RTX 4060; după `IdleShutdownMinutes` procesul dispare și VRAM-ul
revine la valoarea dinainte; închiderea forțată a aplicației nu lasă procesul Python în urmă.
Se măsoară și se notează în `memory.md`: RAM și VRAM în fiecare stare (doar server, PyTorch
încărcat, context CUDA creat) și timpul de pornire la rece și la cald.

---

## Pasul 4 — Proiecte, dataset, unealta Brush

**Scop.** Utilizatorul creează un proiect, adaugă poze bune, marchează defecte.

**Livrabile.**

- `db/migrations/`: `Projects`, `DefectTypes`, `Images`, `Annotations`.
  `Images` ține: cale relativă, etichetă (OK / defect), sursă (fișier / cameră / feedback),
  împărțire (antrenare / test), SHA-256, dimensiuni, cine și când.
- Pagina Projects: creare, redenumire, arhivare; tipuri de defecte definite de utilizator.
- Import: din fișiere sau folder, și captură din cameră (OpenCvSharp4). Se păstrează
  originalul și o copie de lucru 512×512 obținută prin redimensionare cu păstrarea
  proporțiilor și completare. Opțional, o zonă de interes (ROI) per proiect.
- Unealta Brush: desen peste imagine pe un strat de mască, mărimea pensulei, radieră,
  anulare / refacere, zoom și deplasare, alegerea tipului de defect. Masca se salvează ca PNG
  cu un singur canal: 0 = fundal, k = al k-lea tip de defect.
- **Setul fix de test:** la import, o parte din imagini (implicit 20%, stratificat pe
  etichetă) este marcată „test” și blocată. Imaginile aproape identice merg împreună în
  aceeași parte, ca să nu existe aceeași poză și în antrenare, și în test.
- Validare la import: format real al fișierului, dimensiune maximă, nume de fișier curățat.
- **Drepturile pe rădăcina de date** (constatare a review-ului de la Pasul 3). Valoarea
  implicită, `%ProgramData%\Licenta\data`, este într-un folder în care orice cont Windows poate
  crea subfoldere: un alt cont ar putea crea rădăcina înaintea aplicației (și ar fi
  proprietarul ei) sau ar putea adăuga fișiere și legături în folderele proiectelor. Înainte
  de primul fișier scris acolo: aplicația creează rădăcina cu drepturi explicite (fără
  moștenirea de la `%ProgramData%`), refuză să pornească pe o rădăcină al cărei proprietar nu
  este contul curent sau grupul administratorilor, iar deschiderea unui fișier după validarea
  căii nu urmează legături apărute între timp. **Decis de utilizator pe 2026-11-30: datele
  sunt ale unui singur cont Windows.** Valoarea implicită devine `%LOCALAPPDATA%\Licenta\data`,
  unde are acces doar acel cont; verificarea proprietarului rămâne, pentru cazul în care
  rădăcina este mutată din configurare în alt loc.

Risc cunoscut, de discutat cu utilizatorul la acest pas: un defect foarte mic pe o poză mare
poate dispărea la 512×512. Soluții posibile: ROI sau împărțirea imaginii în bucăți.

**Cum s-a făcut** (precizări și abateri față de lista de mai sus, stabilite la execuție;
contractul complet este în `docs/dataset.md`):

- `Images` nu ține o cale relativă, ci `FileKey` (GUID) și `Format`; calea se construiește în
  aplicație din chei. O cale păstrată în bază ar putea fi scrisă de alt client și urmată apoi
  pe alt calculator.
- Prelucrarea imaginilor (decodare, copia 512×512, măști PNG) se face cu **SkiaSharp**, în
  `Licenta.Core`, ca să poată fi testată și pe Linux. ImageSharp, prima alegere, cere de la
  versiunea 3.2 o cheie de licență la build-ul de release. OpenCvSharp4 este folosit doar
  pentru cameră, în proiectul WPF.
- Masca se desenează și se păstrează la 512×512, peste copia de lucru (aceeași geometrie pe
  care o văd modelele).
- ROI-ul se dă în procente din imagine, din formularul proiectului, și poate fi schimbat doar
  cât timp proiectul nu are imagini: copiile de lucru și măștile existente ar deveni altfel
  nepotrivite.
- Procentul de test se alege la crearea proiectului (5–50, implicit 20) și nu se mai schimbă.
- Partea (antrenare / test) o decide aplicația la import, pe etichetă, din hash-ul fișierului;
  baza de date impune ce nu are voie să se întâmple: `Split` nu se modifică niciodată, un
  grup de aproape-duplicate are o singură parte, o imagine din feedback nu poate fi în test.
- „Aproape identice” înseamnă amprente (dHash, 64 de biți) la cel mult 5 biți distanță; un
  grup are cel mult 8 imagini (motivul este în `docs/dataset.md`).
- Tipurile de defecte nu se șterg, doar se dezactivează (valoarea lor apare în măști); cel
  mult 32 pe proiect. Un proiect arhivat nu mai poate fi modificat până la restaurare.
- Rădăcina de date: pe lângă proprietar, se verifică și că nicio regulă de acces nu dă altui
  cont dreptul de a o modifica.

**Teste.** Împărțirea antrenare / test este deterministă și stratificată; aproape-duplicatele
rămân împreună; salvarea și reîncărcarea unei măști dă aceeași mască; fișiere invalide sunt
respinse.

**De verificat pe Windows.** Desenul cu Brush (fluență, anulare), captura din cameră, import
de câteva sute de poze fără blocarea interfeței.

---

## Pasul 5 — Evaluarea datasetului

**Scop.** Înainte de antrenare, aplicația spune dacă pozele sunt destule și bine făcute și ce
anume lipsește. Cerință explicită a utilizatorului.

**Livrabile.**

- `ml/licenta_ml/dataset_quality/`, cu patru grupe de verificări:
  - *Cantitate:* poze OK, poze pe fiecare tip de defect, dezechilibru, mărimea setului de test.
  - *Calitate:* neclaritate (varianța Laplacianului), sub / supraexpunere, rezoluție prea
    mică sau inconsistentă, duplicate și aproape-duplicate, măști goale, minuscule sau
    suspect de mari.
  - *Diversitate:* cât de variate sunt pozele, măsurat în spațiul de trăsături al
    backbone-ului folosit de PatchCore.
  - *Estimare:* curbă de învățare pe 25 / 50 / 75 / 100% din date cu modelul cel mai ieftin
    (PatchCore, cu validare încrucișată) și extrapolarea numărului de poze necesare pentru
    ținta proiectului.
- Rezultat: scor 0–100, verdict roșu / galben / verde, listă de recomandări concrete
  („mai adaugă aproximativ 15 poze cu defectul «zgârietură»”), lista pozelor problematice.
- Praguri implicite, configurabile per proiect: minim 100 poze OK, minim 30 pe fiecare tip de
  defect, minim 368 în setul de test pentru ținta de 99% (cu n poze și zero greșeli, limita
  de jos a intervalului exact de 95% este 0,025^(1/n); 368 este primul n la care ea atinge
  99%). Planul inițial spunea 300, din regula celor trei; vezi mai jos.
- `db/migrations/`: `DatasetEvaluations`. Pagina Dataset arată raportul și istoricul.
- Roșu blochează antrenarea. Galben o permite, cu avertisment înregistrat.

**Teste.** Dataseturi sintetice construite special: prea puține poze, poze neclare, duplicate,
măști goale, dezechilibru — fiecare trebuie prins și raportat cu recomandarea potrivită.

**Gata când.** Fiecare verificare are un test care o declanșează și unul care nu.

**De verificat pe Windows.** Rularea pe un dataset real; timpul de rulare pe GPU.

**Cum s-a făcut (abateri și precizări).** Contractul complet este `docs/evaluare-dataset.md`.

- Backbone-ul este WideResNet50-2 cu ponderile publicate de `timm` (`wide_resnet50_2.tv_in1k`),
  dar definiția rețelei este proprie, în `licenta_ml/models/backbone.py`, fără pachetele `timm`
  și `torchvision`: sunt necesare doar straturile până la `layer3`, iar fără ele serverul are
  cu două dependențe mari mai puțin. Fișierul de ponderi este descărcat de `ml/setup.ps1` și
  verificat prin SHA-256; serverul nu accesează rețeaua.
- Pragul pentru setul de test nu este o valoare separată: proiectul are o țintă de acuratețe
  (`TargetAccuracyPermille`), din care rezultă mărimea setului de test. Inițial prin regula
  celor trei (300 pentru 99%); din decembrie 2026 prin intervalul exact Clopper–Pearson cu
  două cozi, același cu care pagina Training decide „ținta este susținută” (368 pentru 99%),
  ca evaluarea și antrenarea să nu mai dea două numere diferite pentru același lucru.
- Verificările întorc coduri și numere; textele recomandărilor se compun în aplicație, din
  resurse, în limba aleasă.
- Estimarea folosește un PatchCore redus (256×256, bancă de memorie aleasă aleator) și
  raportează AUROC prin validare încrucișată pe partea de antrenare. Este afișată ca estimare
  a separabilității, nu ca acuratețe.
- „Roșu blochează antrenarea”: la acest pas starea este calculată și afișată în pagina Dataset
  (`TrainingReadiness`). Blocarea efectivă se face la Pasul 6, în procedura care pornește o
  antrenare, pe baza ștampilei datasetului și a verdictului păstrate în `DatasetEvaluations`.
- O evaluare este legată de starea datasetului prin „ștampilă”; orice schimbare a datasetului
  sau a pragurilor o face depășită.

---

## Pasul 6 — Antrenarea inițială

**Scop.** Din dataset rezultă modelul Champion v1, cu metrici măsurate cinstit.

**Livrabile.**

- `ml/licenta_ml/models/`:
  - **PatchCore** — implementare proprie, compactă, peste un backbone `timm` preantrenat,
    antrenată doar pe poze OK.
  - **SegFormer** — encoder preantrenat (varianta B0 sau B1), ajustat pentru segmentarea
    tipurilor de defecte; vede contextul global.
  - **U-Net++** — `segmentation_models_pytorch`, encoder ușor; vede detaliul local.
  - **Meta-model** — regresie logistică peste scorurile celor trei (scor de anomalie,
    probabilitate maximă și arie pe tip de defect), calibrată. Decide OK / DEFECT; tipul
    defectului vine din segmentare.
- `ml/licenta_ml/training/`: antrenare pe rând, precizie mixtă, oprire timpurie, seed fix, anulare,
  progres. **Predicții out-of-fold** (validare încrucișată în 5 părți) pentru meta-model.
- Pragul de decizie se alege pe validare, pentru rata de defecte ratate cerută de proiect.
- Evaluare **doar pe setul fix de test**: acuratețe, defecte ratate, rebuturi false, AUROC,
  pe fiecare tip de defect, cu interval de încredere. „Peste 99%” se afișează doar dacă
  limita de jos a intervalului o susține.
- Ponderile se salvează ca `safetensors`; meta-modelul ca JSON (coeficienți), nu pickle.
- `db/migrations/`: `Models` (versiune, stare champion / challenger / arhivat, metrici, căi,
  SHA-256 al ponderilor), `TrainingRuns`.
- Pagina Training: pornire, progres, anulare, raport final.

**Validarea implementării.** PatchCore se rulează pe o categorie din setul public MVTec AD
(folosit doar local, nu intră în repo). Dacă AUROC pe imagine iese sub 0,98, implementarea se
consideră greșită și nu se merge mai departe.

**Teste.** Pe CPU, cu imagini sintetice mici: fiecare model face un pas de antrenare și unul
de inferență; nicio imagine de test nu ajunge în antrenare (test care verifică explicit);
salvare și reîncărcare dau aceleași predicții.

**De verificat pe Windows.** Antrenare completă pe GPU, consumul de VRAM, durata, metricile.

**Cum s-a făcut (abateri și precizări).** Contractul complet este `docs/antrenare.md`; forma
jobului este în `docs/api.md`, „Tipul `training`”.

- SegFormer (MiT-B0) și U-Net++ au definițiile rețelelor scrise în proiect, fără pachetele
  `segmentation_models_pytorch`, `timm` și `torchvision` (decizia utilizatorului din
  2026-12-04, aceeași ca pentru backbone la Pasul 5): rezultatul este același, fără trei
  dependențe mari. Ponderile preantrenate sunt fișiere `safetensors` descărcate de
  `ml/setup.ps1` de la o revizie fixată și verificate prin SHA-256.
- „Căi” în tabelul `Models`: înlocuite de o cheie (`ModelKey`) și de nume fixe de fișiere, din
  același motiv ca la imagini (`docs/dataset.md`): baza nu păstrează căi.
- „Rata de defecte ratate cerută de proiect” este un parametru al fiecărei antrenări
  (`MaxMissRatePermille`, păstrat în `TrainingRuns`), cu valoarea implicită dedusă din ținta
  de acuratețe a proiectului (1 − țintă). Nu este o setare a proiectului: ar fi schimbat
  ștampila datasetului fără ca datele să se fi schimbat.
- Primul model reușit al unui proiect devine Champion. Un model antrenat ulterior devine
  Challenger și poate fi făcut Champion doar explicit, de un Admin (`usp_Models_SetChampion`).
  Promovarea automată, cu regula ei, rămâne a Pasului 8.
- Poarta antrenării (evaluare actuală, care nu este roșie) este impusă de bază în
  `usp_TrainingRuns_Start`, iar numerele matricei de confuzie ale unui model trebuie să se
  potrivească cu mărimea setului de test numărată de bază la pornire.
- Acuratețea și intervalele ei afișate sunt recalculate în aplicație din matricea de confuzie
  păstrată în bază; valorile calculate de server sunt doar comparate cu ele.
- „Calibrată”, la meta-model: regresia logistică regularizată dă direct probabilități, iar
  pragul nu se alege pe probabilitățile ei „în eșantion”, ci pe cele ale unui meta-model refăcut
  fără partea prezisă (out-of-fold și la acest nivel). Nu există un pas separat de calibrare.
- Ponderile MiT-B0 (SegFormer): depozitul oficial `nvidia/mit-b0` are pe ramura principală doar
  un fișier pickle. Se folosește conversia `safetensors` publicată în același depozit de robotul
  de conversie Hugging Face (o cerere de modificare neintegrată, fixată prin identificatorul ei
  de commit și prin SHA-256). Conținutul a fost comparat o dată, tensor cu tensor, cu fișierul
  oficial (încărcat cu `weights_only=True`): identic. Licența acestor ponderi este cea NVIDIA,
  doar pentru utilizare necomercială; encoderul ResNet-34 (U-Net++) este Apache-2.0.
- Validarea PatchCore pe MVTec AD s-a făcut pe trei categorii (`bottle`, `metal_nut`,
  `zipper`), nu pe una; rezultatele sunt în `memory.md`.
- Rețelele finale de segmentare țin și ele deoparte o bucată de validare și păstrează cea mai
  bună epocă, la fel ca modelele părților. Prima variantă (toate pozele, număr fix de epoci,
  fără validare) a dat în proba din aplicație un U-Net++ final care nu găsea niciun defect.
- Cât rulează o antrenare, sesiunea este verificată în continuare o dată pe minut, chiar cu
  ecranul blocat (`ISessionGuard.KeepSessionAlive`, `docs/auth.md`): altfel o antrenare mai
  lungă de o oră, lăsată cu ecranul blocat, își pierdea modelul la înregistrare.
- **O antrenare nu este oprită de nicio limită de timp** (cerut de utilizator pe 2026-12-05).
  Când sesiunea se încheie sub ea (12 ore de la autentificare sau revocare), fereastra se
  blochează în loc să iasă la login, antrenarea continuă, iar rezultatul este înregistrat după
  deblocare, cu sesiunea nouă. Aplicația cere sistemului să nu intre singur în repaus cât
  durează antrenarea.
- **Un proiect se antrenează o singură dată în același timp** (cerut de utilizator pe
  2026-12-05; migrarea 006). O rulare are un lease, reînnoit de aplicație la 15 secunde fără
  sesiune; pornirea pe un proiect cu o rulare vie este refuzată (7), iar o rulare al cărei
  lease are peste 60 de secunde este abandonată ca înainte. Planul inițial abandona orice
  rulare rămasă `running`.

---

## Pasul 7 — Inspecția

**Scop.** Operatorul inspectează poze dintr-un folder sau de la o cameră live și vede
verdictul.

**Livrabile.**

- `ml/licenta_ml/inference/`: modelul Champion al proiectului încărcat o dată în VRAM, încălzit;
  endpoint de inferență pentru cale de fișier (folder) și pentru imagine trimisă în cerere
  (cameră).
- Pagina Inspection: alegerea sursei, verdict OK / DEFECT, tipul defectului, scor, overlay
  peste imagine (desenat în WPF din masca primită), timp de răspuns.
- Cameră: OpenCvSharp4, captură pe fir de fundal, cadrele vechi se aruncă dacă inferența
  rămâne în urmă.
- `db/migrations/`: `Inspections` (imagine, verdict, scoruri, versiunea modelului, utilizator,
  moment).
- Pagina History: filtre, detaliu, export CSV.

**Teste.** Inferența pe o imagine sintetică dă aceeași ieșire ca la antrenare; folder cu
fișiere invalide nu oprește lotul; istoricul se scrie o singură dată per imagine.

**De verificat pe Windows.** Camera reală, timpul per imagine pe GPU, stabilitate la rulare
îndelungată (memorie, VRAM).

**Cum s-a făcut (abateri și precizări).** Contractul complet este `docs/inspectie.md`; partea
de server este în `docs/api.md`, „Inferența (Pasul 7)”.

- **Copia de lucru 512×512 o face aplicația, nu serverul**, cu același cod ca la import și cu
  zona de interes a proiectului; serverul primește doar PNG-uri de 512×512. O a doua
  implementare a decupării, în Python, s-ar fi putut abate de la cea de la antrenare.
- **Aplicația trimite poza în cerere și pentru folder**, nu doar pentru cameră. Forma cu cale de
  fișier a endpoint-ului există și este testată, dar aplicația nu o folosește: serverul nu
  citește nimic din folderele utilizatorului.
- **Camera: verdict continuu pe cel mai nou cadru, doar afișat; în istoric ajunge un cadru la
  „Record” și, dacă utilizatorul a ales un interval în secunde, câte unul la fiecare interval.
  Intervalul se păstrează pe proiect (migrarea 008).**
  Planul nu spunea ce se înregistrează; fără un semnal de la linie, fiecare cadru ar fi însemnat
  zeci de rânduri pe secundă pentru aceeași piesă.
- **Se păstrează cele mai noi 10 000 de inspecții pe proiect**; cele mai vechi sunt șterse de
  baza de date la înregistrarea uneia noi, iar aplicația le șterge fișierele.
- O sesiune de inspecție pe server există doar cât o inspecție este în curs și nu există în
  același timp cu un job de antrenare sau de evaluare (`409 gpu_busy`, în ambele sensuri). O
  antrenare cerută cât rulează o inspecție este refuzată de aplicație înainte de a înregistra
  rularea.
- Pe un calculator rulează o singură copie a aplicației: două copii ar porni două servere ML pe
  aceeași placă video.
- O inspecție în curs contează ca activitate: fereastra nu se blochează singură cât rulează, iar
  sistemul nu intră singur în repaus.
- „Folder cu fișiere invalide nu oprește lotul” este adevărat pentru fișierele care nu sunt poze
  bune; o eroare de disc sau de bază de date oprește lotul, cu mesaj.
- Zona de interes a unui proiect nu se mai poate schimba cât proiectul are un model (migrarea
  007 re-creează `app.usp_Projects_SetRoi`): inspecția taie pozele cu zona curentă.
- Inspecția folosește doar modelul Champion; baza refuză un rezultat dat de alt model, iar
  versiunea modelului este scrisă de ea, nu primită de la aplicație.
- Încărcarea modelului are o limită pe server (150 s, `504 load_timeout`): o încărcare la care
  aplicația a renunțat nu lasă placa video ocupată.

---

## Pasul 8 — Feedback și re-antrenare automată

**Scop.** Corecțiile operatorului îmbunătățesc modelul fără intervenție, dar fără riscul de a
înlocui un model bun cu unul mai slab.

**Livrabile.**

- În Inspection: butoane OK / NOK pe fiecare rezultat și Brush rapid opțional.
- `db/migrations/`: `FeedbackItems`. Imaginile confirmate intră **doar în antrenare**.
- Prag N per proiect (implicit 50). Când se atinge, re-antrenarea este pusă în așteptare și
  pornește când GPU-ul este liber (inspecția live oprită) sau la cererea unui Admin.
- `ml/licenta_ml/retraining/`: antrenează un Challenger, trece din nou prin evaluarea datasetului, îl
  compară cu Championul pe același set fix de test.
- Regula de promovare: Challengerul nu ratează mai multe defecte decât Championul **și** este
  mai bun la scorul general. Altfel rămâne Championul. Rezultatul și raportul se scriu în SQL
  în ambele cazuri.
- Promovare: ponderile se înlocuiesc atomic, modelul se reîncarcă în VRAM, Championul vechi
  se arhivează și poate fi readus de un Admin.
- Extinderea setului de test este posibilă doar explicit, de către un Admin, și declanșează
  reevaluarea Championului pe setul nou.

**Teste.** Challenger mai slab nu este promovat; Challenger mai bun este; o imagine din
feedback nu ajunge niciodată în test; promovare întreruptă la jumătate lasă Championul intact.

**De verificat pe Windows.** Un ciclu complet: inspecție, feedback, re-antrenare, promovare.

**Cum s-a făcut (abateri și precizări).** Contractul complet este `docs/feedback.md`; partea de
server este în `docs/api.md`, „Tipul `model_evaluation` (Pasul 8)”.

- **Re-antrenarea este condusă de aplicație (`Licenta.Core/Retraining`), nu de serverul Python.**
  Ea refolosește evaluarea datasetului și antrenarea existente; `ml/licenta_ml/retraining/` are
  doar jobul `model_evaluation`, care măsoară din nou Championul pe setul de test curent, cu
  același cod ca etapa de test a antrenării.
- **Regula de promovare o aplică baza de date**, într-o singură tranzacție
  (`app.usp_Retraining_Complete`): Challengerul este promovat dacă nu ratează mai multe defecte
  decât Championul **și** clasifică corect mai multe poze de test. „Scorul general” este deci
  numărul de poze de test clasificate corect; la egalitate rămâne Championul (un Admin îl poate
  schimba de mână). Baza refuză comparația dacă între timp s-a schimbat Championul sau setul de
  test, ori dacă modelul numit nu a fost antrenat în această re-antrenare.
- **„Ponderile se înlocuiesc atomic” înseamnă o schimbare de stare în bază.** Fiecare model are
  folderul lui; promovarea schimbă doar cine este Champion, iar inspecția următoare îl încarcă.
  O promovare întreruptă nu poate lăsa un Champion pe jumătate.
- **Re-antrenarea rulează doar într-o sesiune de Admin**, inclusiv cea automată: toate
  procedurile ei cer rolul Admin. Cu un Operator autentificat, o re-antrenare datorată așteaptă.
  Pornirea automată se încearcă periodic, după oprirea unei inspecții și după feedback-ul care
  atinge pragul, doar când fereastra nu este blocată și nimic altceva nu rulează în ea.
- **Feedback-ul se dă o singură dată pe inspecție, din pagina Inspection**, și nu se mai schimbă;
  o poză confirmată greșit o corectează un Admin din pagina Dataset.
- **Poza confirmată este copiată în dataset de baza de date, mereu în partea de antrenare**; este
  refuzată dacă proiectul are deja aceeași poză sau dacă este aproape identică cu o poză din
  setul de test (altfel ar ajunge în antrenare o copie a unei poze de test).
- **Pozele în așteptare sunt consumate la pornirea re-antrenării**, chiar dacă ea eșuează: o
  re-antrenare care nu poate reuși nu este reluată la nesfârșit; un Admin o poate porni oricând.
- **Nu există o acțiune separată „reevaluează Championul”.** Setul de test crește doar prin
  importurile unui Admin, iar Championul este măsurat din nou pe setul curent la fiecare
  re-antrenare; rezultatul se păstrează în `Retrainings`.
- Se păstrează cele mai noi 10 000 de rânduri de feedback și 50 de re-antrenări pe proiect.

---

## Pasul 9 — Camera de rețea (RTSP)

Pas adăugat pe 2026-12-14, la cererea utilizatorului: prima parte din „integrarea IoT”
(camera ca senzor de rețea). Publicarea rezultatelor prin MQTT și serverul web propriu au fost
discutate în aceeași zi și **nu** fac parte din acest pas.

**Scop.** Pe lângă camera locală (USB, după număr), aplicația poate folosi o cameră IP, prin
RTSP, la fel în pagina Dataset (poze pentru dataset) și în pagina Inspection (inspecție live).

**Decizii.**

| Decizie | Motiv |
|---|---|
| Aplicația este doar **client** RTSP: deschide ea conexiunea, nu ascultă pe niciun port | Regula „nimic nu ascultă în rețea” rămâne întreagă |
| O singură cameră de rețea **pe stație** (pe contul Windows), nu pe proiect; fără migrare | Camera ține de locul în care stă calculatorul; parola ei nu are ce căuta în baza de date |
| Adresa, utilizatorul și parola camerei stau într-un singur fișier sub rădăcina de date (`station/network-camera.bin`), criptat cu DPAPI pentru contul Windows curent | Niciun secret în repo, în bază sau în log; rădăcina de date are deja drepturi doar pentru contul curent |
| Doar un **Admin** o poate seta, schimba sau șterge (pagina Settings); un Operator doar alege între „locală” și „de rețea” | Operatorul nu trimite aplicația spre o adresă aleasă de el. Verificarea este în aplicație: fișierul este al contului Windows, nu al bazei de date, deci cine are contul Windows îl poate șterge oricum (ca pe `appsettings.Local.json`) |
| Se acceptă doar `rtsp://` și `rtsps://`, cu gazdă, port (implicit 554, respectiv 322), cale și interogare validate; utilizatorul și parola se introduc separat, niciodată în adresă | OpenCV ar deschide cu același apel și fișiere sau alte protocoale; o parolă în adresă ar ajunge afișată în pagini |
| Parola păstrată se refolosește doar dacă gazda, portul și utilizatorul rămân aceleași; altfel trebuie tastată din nou | O adresă schimbată nu primește parola altei camere |
| Fluxul se citește prin FFmpeg-ul livrat cu OpenCvSharp (`opencv_videoio_ffmpeg`), cu transport TCP, limită de timp la deschidere (8 s) și la citire (5 s) | Fără pachet nou; un flux mort nu ține un fir blocat la nesfârșit |
| Un cadru primit trece prin aceleași limite de mărime ca o poză importată (`DatasetRules.IsValidImageSize`) | Ce vine din rețea este nesigur |
| Când fluxul se întrerupe, aplicația încearcă de 3 ori (numărate de la ultimul cadru primit) să îl redeschidă, cu pauză de 2 s, apoi oprește camera cu un mesaj; la fel se anunță acum și o cameră locală care nu mai trimite nimic | Cerut de utilizator: câteva reconectări, apoi oprire cu mesaj. Înainte, o cameră care murea lăsa o poză înghețată, fără mesaj |
| Dacă există o cameră de rețea setată, ea este alegerea implicită în pagini | Adminul a setat-o ca să fie folosită |

**Livrabile.**

- `Licenta.Core/Camera/`: `CameraSource` (locală cu număr, sau de rețea), rezultatul deschiderii
  (`CameraOpenStatus`), `NetworkCameraAddress` (validare), `INetworkCameraStore` și
  `NetworkCameraStore` (fișierul criptat), `ISecretProtector`.
- `ICameraService.OpenAsync(CameraSource)`; `ICameraSession.Lost` (camera s-a oprit singură) și
  `ICameraSession.IsReconnecting` (fluxul este întrerupt și se încearcă redeschiderea: paginile
  spun că imaginea afișată este ultima primită).
- `Licenta/Services/OpenCvCameraService.cs`: deschiderea prin FFmpeg, limitele de timp,
  reconectarea, limita de mărime a cadrului; `Licenta/Services/DpapiSecretProtector.cs`.
- Pagina Settings: cardul „Network camera” (doar Admin): adresă, utilizator, parolă, Save,
  Test connection, Remove.
- Paginile Inspection și Dataset: alegerea „Local” / „Network” lângă numărul camerei.
- Texte în engleză și română.
- `docs/camera-retea.md`: contractul pasului și limitele.
- `tools/rtsp-test/`: un server RTSP minim, pentru probe pe același calculator, și un program
  care conduce serviciul real de cameră pe el (`probe/`).

**Limite acceptate (de scris în lucrare).**

- RTSP simplu nu este criptat (nici imaginea, nici autentificarea Basic); camera stă pe
  rețeaua izolată a liniei. `rtsps://` este acceptat, dar certificatul camerei nu este verificat
  de FFmpeg în mod implicit.
- Camera este un dispozitiv de încredere în privința protocolului: decodarea fluxului se face
  în FFmpeg, cu versiunea fixată o dată cu pachetul OpenCvSharp.
- Fișierul cu setările este legat de contul Windows și de calculator: mutat pe alt calculator
  sau citit din alt cont, este tratat ca „nicio cameră setată”.

**Gata când.**

- Cu o cameră de rețea setată, pagina Inspection inspectează cadre venite prin RTSP și pagina
  Dataset importă un cadru; cu fluxul oprit în timpul rulării, aplicația încearcă să se
  reconecteze și apoi se oprește cu mesaj, fără să blocheze fereastra.
- O adresă care nu este `rtsp://` sau `rtsps://` este refuzată înainte de a ajunge la OpenCV.
- Un Operator nu vede cardul din Settings, iar depozitul îi refuză salvarea.
- Parola nu apare în fișierul de pe disc în clar, în log sau în vreo proprietate afișată.
- Testele trec, inclusiv proba cu un flux RTSP real pe `127.0.0.1` (cu și fără parolă).

## Pasul 9b — Mai multe camere

Pas adăugat pe 2026-12-14, la cererea utilizatorului, după ce camera de rețea a fost probată cu
un telefon: mai multe camere salvate deodată, alese după nume, și o pagină proprie pentru ele.
Contractul complet este în `docs/camera-retea.md`.

**Scop.** O stație păstrează mai multe camere de rețea, fiecare cu un nume obligatoriu. În
paginile Dataset și Inspection se alege felul („Local” sau „Network”), apoi camera, dintr-o
listă cu numele lor. Camerele se administrează într-o pagină nouă, „Cameras”, cu două file:
Network și Local.

**Decizii.**

| Decizie | Motiv |
|---|---|
| Cel mult **16** camere de rețea pe stație, într-un singur fișier criptat (forma `v2`); fișierul Pasului 9 este citit ca o cameră cu numele gazdei | Interpretarea cererii: „mai multe camere salvate”, nu inspecție pe mai multe camere deodată; vechea cameră nu se pierde |
| Se folosește **o singură cameră o dată** în fiecare pagină, aleasă din listă | Cererea: „să poți da click pe cea care îți trebuie” |
| Numele este obligatoriu, unic pe stație (fără deosebire între litere mari și mici), cel mult 64 de caractere | Camera este aleasă după nume |
| Pagina „Cameras” este doar pentru **Admin**, după History în meniu; cardul din Settings a fost mutat acolo | Cererea: un tab special în panoul din stânga; doar Adminul schimbă camere |
| Camerele locale apar cu numele din Windows (DirectShow), în ordinea în care le deschide OpenCV | Numărul camerei nu spunea care este |
| Alegerea din listă se ține în memorie, pe fel de cameră; nu se salvează | O alegere salvată ar putea indica o cameră care nu mai există |
| Ștergerea unei camere cere confirmare; „Test connection” este oferit doar pentru ce este salvat, iar un mesaj spune când trebuie salvat întâi | Cerut după proba Pasului 9 (butonul de test fără explicație) |

**Livrabile.**

- `NetworkCameraStore`: listă, nume, identificator, limita de 16, migrarea fișierului vechi,
  scrierea în doi pași (`network-camera.next.bin`); `CameraSource.Network(id)`.
- `ICameraService.ListNetworkCamerasAsync` și `ListLocalCamerasAsync`;
  `Licenta/Services/LocalCameraList.cs` (enumerarea DirectShow).
- `CamerasViewModel` și pagina `CamerasPage` (file Network și Local: listă, editor, Save, Test
  connection, Remove cu confirmare, Cancel; lista camerelor locale cu Refresh și Test).
- `CameraChoiceViewModel`: listele, alegerea pe fel, camera nou adăugată devine implicită.
- Paginile Dataset și Inspection: lista „Which camera” în locul numărului camerei.
- Texte în engleză și română; `docs/camera-retea.md` adus la zi.

**Gata când.**

- Adminul adaugă câteva camere cu nume, le schimbă, le testează și le șterge (cu confirmare);
  un nume lipsă sau dublat și a 17-a cameră sunt refuzate cu mesaj.
- Dataset și Inspection arată camerele de felul ales, după nume, și o deschid pe cea aleasă.
- Camera salvată de Pasul 9 apare după actualizare, cu parola ei.
- Un Operator nu vede pagina Cameras, iar depozitul îi refuză orice schimbare.
- Nimic din nume, adresă, utilizator sau parolă nu ajunge în log; parola nu apare în fișier în
  clar și nu trece de la o cameră la alta.

## Pasul 10 — Finalizare

**Scop.** Proiectul poate fi instalat, prezentat și predat.

**Livrabile.**

- Teste cap-coadă pe un dataset mic.
- Trecere completă de securitate pe tot codul și verificarea tuturor dependențelor.
- Măsurători de performanță reale: timp de login, timp per inspecție, durată de antrenare,
  consum de VRAM.
- `docs/instalare.md` (de la zero pe un calculator nou) și `docs/manual-utilizator.md`.
- `docs/licenta/`: material pentru lucrarea scrisă — arhitectură, justificarea alegerilor,
  rezultate, limite.
- Build de release.

**Gata când.** Un calculator curat poate fi adus în stare de funcționare urmând doar
`docs/instalare.md`.
