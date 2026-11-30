# memory.md — starea proiectului

Fișierul acesta spune unde am ajuns. Se actualizează la finalul fiecărui pas.
Ultima actualizare: 2026-11-30, după încercarea camerei reale (Pasul 4 era deja închis).

## Unde suntem

**Pașii 0, 1, 2, 3 și 4 sunt terminați.** Aplicația are acum proiecte (câte unul pentru
fiecare produs sau linie), tipuri de defecte, import de imagini din fișiere, dintr-un folder
sau din cameră, copia de lucru 512×512, setul fix de test și unealta Brush pentru marcarea
defectelor. Paginile Training, Inspection și History sunt încă goale. Urmează Pasul 5, care
pornește când utilizatorul spune „fă pasul 5” (protocolul este în skill-ul `pas`, specificația
în `docs/plan.md`).

Baza reală `LicentaDb` este la schema 3: pe 2026-11-30, după închiderea pasului și la cererea
utilizatorului, a fost rulat `.\db\setup.ps1` (doar migrarea 003, fără ștergere; „Schema
version: 3”, „Users exist: yes”). Aplicația nu a fost pornită pe ea în sesiune.

| Pas | Conținut | Stare |
|---|---|---|
| 0 | Fundație: structură, reguli, plan, skill-uri, diagramă, review cod existent | gata |
| 1 | Bază de date nouă, autentificare, sesiuni, roluri Admin/Operator | gata; verificat pe Windows |
| 2 | Scheletul interfeței: WPF-UI, MVVM, navigare pe roluri, limbă en/ro, pagina Users | gata; verificat pe Windows |
| 3 | Serverul Python (FastAPI), pornit la cerere și oprit după inactivitate, GPU, contractul API | gata; verificat pe Windows |
| 4 | Proiecte, import poze OK, unealta Brush, dataset 512×512 | gata; verificat pe Windows, inclusiv cu camera reală |
| 5 | Modulul de evaluare a datasetului | în lucru (branch `pas-5-evaluare-dataset`; contractul este în `docs/evaluare-dataset.md` și `docs/api.md`) |
| 6 | Antrenarea inițială, model Champion v1 | neînceput |
| 7 | Inspecție din folder sau cameră live, verdict + overlay, istoric | neînceput |
| 8 | Feedback operator, coadă, prag N, Challenger vs. Champion, promovare | neînceput |
| 9 | Teste cap-coadă, ghid de instalare, documentație pentru licență | neînceput |

## Ce s-a făcut la Pasul 4

Branch `pas-4-proiecte-dataset`, adus în `master`. Lucrat într-o sesiune pornită direct pe
calculatorul utilizatorului (Windows), deci și verificat acolo. Contractul pasului este
`docs/dataset.md`; abaterile de la plan sunt trecute în `docs/plan.md`, la Pasul 4.

- **Baza de date** — migrarea `003_projects_dataset.sql`: tabelele `Projects`, `DefectTypes`,
  `Images`, `Annotations` și 14 proceduri în schema `app`, toate cu sesiune de Admin verificată
  în bază. `SchemaInfo.ExpectedVersion` este 3. Baza păstrează chei (GUID-uri), nu căi.
  Ce apără setul de test indiferent de client: nicio procedură nu modifică `Split`; un grup de
  aproape-duplicate are o singură parte (impus și de o vedere indexată); o imagine din
  feedback nu poate fi în test.
- **Rădăcina de date** — implicit `%LOCALAPPDATA%\Licenta\data` (decizia utilizatorului).
  La pornire aplicația o creează cu drepturi explicite (doar contul curent, SYSTEM și
  Administrators, fără moștenire), refuză una deținută sau modificabilă de alt cont și o ține
  deschisă cât rulează, ca să nu poată fi înlocuită. Fișierele se deschid fără a urma legături
  (`SafeFile`).
- **Import** (`DatasetService`) — din fișiere, dintr-un folder (cu subfoldere) sau din cameră.
  Formatul se citește din conținut (JPEG, PNG, BMP, WebP), limitele se verifică din antet
  înainte de decodare (cel mult 50 MB, 12000 px pe latură, 40 de milioane de pixeli). Se
  păstrează originalul neschimbat și copia de lucru 512×512 (orientare EXIF, ROI, completare
  cu negru). Un fișier respins nu oprește restul; importul poate fi oprit și păstrează ce a
  adăugat.
- **Setul fix de test** (`SplitPlanner`) — partea se decide o singură dată, la import, pe
  etichetă, din hash-ul fișierului; numărul de imagini de test rămâne la cel mult o imagine
  de procentul proiectului (5–50%, implicit 20, ales la creare). Aceeași poză salvată altfel
  (alt format, altă calitate, altă mărime) merge în aceeași parte cu originalul.
- **Brush** — `MaskDocument` (logica: pensulă, radieră, anulare / refacere în 64 de pași,
  „modificat față de ce e salvat”) și `MaskCanvas` (mouse, zoom cu rotița, mutare cu butonul
  drept). Masca este un PNG 512×512 cu un canal: 0 = fundal, k = tipul de defect numărul k.
- **Interfața** — pagina Projects (creare, editare, arhivare / restaurare, ROI în procente,
  tipuri de defecte) și pagina Dataset (alegerea proiectului, import cu progres și oprire,
  lista cu miniaturi și filtru, editorul, eticheta OK / defect, ștergere, panoul camerei).
  126 de texte noi, în engleză și română.
- **Pachete noi** — `SkiaSharp` 4.158.0 (prelucrarea imaginilor, în `Licenta.Core`),
  `OpenCvSharp4` 4.14.0.20261127 cu `runtime.win` (doar camera, în proiectul WPF),
  `SkiaSharp.NativeAssets.Linux.NoDependencies` (doar în teste, pentru mediul cloud).
- **Teste** — C#: 1986 în total (1108 la sfârșitul Pasului 3), din care 31 de integrare noi pe
  SQL Server real pentru migrarea 003.

Cum s-a lucrat: contractul, stocarea, prelucrarea imaginilor, împărțirea antrenare / test,
serviciile, view-model-urile și interfața WPF au fost scrise de sesiunea principală; un
subagent Opus a scris migrarea 003, accesul la date și testele de integrare (cu două
verificări prin stricare intenționată); un subagent Sonnet testele unitare (18 mutații ale codului, 17 prinse de un test, una echivalentă); un alt subagent Opus a făcut review-ul
independent. Tot codul SQL a fost citit de sesiunea principală doar în parte (schema și
`usp_Images_Add`); restul se sprijină pe testele de integrare și pe review.

### Verificat la Pasul 4 (pe Windows, 2026-11-30)

- Build al soluției: 0 erori, 0 avertismente. `dotnet list package --vulnerable` pe cele trei
  proiecte: nimic.
- Teste C#: 1983 trec, 3 sărite (cer dreptul de a crea legături simbolice, pe care contul nu
  îl are; cazurile echivalente cu joncțiuni rulează), rulate de două ori la rând cu
  `LICENTA_TEST_SQL` (LocalDB) și `LICENTA_TEST_ML` setate. Mediul Python din această clonă
  este fără PyTorch (`ml\setup.ps1 -SkipTorch`).
- `db\setup.ps1` pe `localhost\SQLEXPRESS`, cu Windows PowerShell 5.1: bază nouă cu 001, 002
  și 003 aplicate. Drumul real (o bază la schema 2 adusă la 3) a fost verificat doar de
  review, pe LocalDB, nu pe `LicentaDb`.
- Aplicația pornită pe o bază de probă (`LicentaVerify4`, ștearsă la final) și pe un folder
  de date de probă (`%LOCALAPPDATA%\Licenta\data-verify4`, șters la final), condusă prin UI
  Automation și cu mouse real pe suprafața de desen:

| Verificare | Rezultat |
|---|---|
| Rădăcina de date | Creată la pornire; proprietar contul curent; ACL protejat, cu reguli doar pentru contul curent, SYSTEM și Administrators |
| Rădăcină nesigură | Cu un folder în care `Users` are drept de modificare: aplicația arată mesajul despre folderul de date (în limba din configurare) și se închide; motivul este în log |
| Rădăcina nu poate fi înlocuită | Cât rulează aplicația, redenumirea folderului de date este refuzată de Windows |
| Projects | Nume gol și procent de test greșit refuzate cu mesajul lor; proiect creat și selectat; nume duplicat (cu altă scriere a majusculelor) refuzat; editare; arhivare cu confirmare; restaurare |
| Tipuri de defecte | Adăugare (numerotate 1, 2), nume duplicat refuzat |
| ROI | Zonă invalidă refuzată; 25 / 25 / 50 / 50% salvată pe un proiect fără imagini; copia de lucru arată doar mijlocul pozei; pe un proiect cu imagini câmpurile sunt blocate, cu explicație |
| Import de 300 de poze (JPEG 1600×1200) dintr-un folder | 7,3 s în total; interfața a răspuns în cel mult 66 ms în timpul importului; 60 în test (exact 20%) |
| Fișiere invalide | 5 din 5 respinse (text numit `.jpg`, JPEG trunchiat, PNG de 8×8, GIF numit `.png`, fișier gol), cu explicația criteriilor |
| Duplicate | Copia exactă: „deja în proiect”; aceeași poză la calitate 60 și redimensionată: adăugate, în aceeași parte cu originalul |
| 40 de poze cu defect | 8 în test (20%) |
| Brush | Desen peste defect, al doilea tip de defect (altă culoare), radieră, anulare / refacere, zoom cu rotița, mutare cu butonul drept, „Fit”, salvare; Ctrl+S și Ctrl+Z |
| Masca | Fișierul apare pe disc; rândul din listă arată „Marked”; după repornirea aplicației imaginea este tot marcată și editorul se deschide fără eroare (suprapunerea reîncărcată nu a fost privită într-o captură) |
| Schimbarea imaginii cu desen nesalvat | Întrebarea „Save the mask?”, cu Save și Discard |
| „Mark as OK” | Confirmare (Cancel nu schimbă nimic); adnotarea dispare din bază și fișierul măștii de pe disc |
| Ștergere | Confirmare; rândul și cele două fișiere dispar (341 de rânduri, 341 + 341 de fișiere) |
| Proiect arhivat | În Dataset, importul este dezactivat |
| Import oprit la jumătate | 82 din 300 adăugate; rânduri în bază = fișiere originale = copii de lucru (85 / 85 / 85) |
| Cameră inexistentă (numărul 7) | Mesajul „The camera could not be opened…”, fără blocare |
| Română | Paginile Projects și Dataset, mesajele și dialogurile sunt în română |

Bug-uri găsite la verificarea în aplicație și reparate (testele unitare nu le puteau vedea,
pentru că apar doar cu controalele WPF legate): pagina Dataset se întindea la nesfârșit pe
verticală, deci lista nu era virtualizată; la reîncărcarea unei liste, controlul își golea
selecția și o scria înapoi, ceea ce pierdea proiectul curent și putea închide editorul; un
proiect abia creat nu devenea cel selectat dacă era deja altul selectat; intrările listelor
de proiecte și de tipuri de defecte nu aveau nume pentru cititoarele de ecran.

### Ce a găsit review-ul independent și ce s-a făcut

Review-ul a atacat procedurile ca un cont cu doar rolul `licenta_app` (toate cele 14 refuză
orice token invalid, de Operator, expirat sau al unui Admin dezactivat, fără să scrie nimic;
39 188 de apeluri simultane amestecate, nicio interblocare), a comparat regula de text din
bază cu cea din C# pentru toate cele 65 536 de caractere (nicio diferență), a încercat
legături, joncțiuni schimbate în timpul scrierii, căi UNC și `subst`, și imagini ostile
(toate cele 8 orientări EXIF, CMYK, 16 biți, WebP animat, fișiere deghizate). Nimic critic.
Fiecare constatare a fost verificată în cod înainte de reparație.

| Constatare | Rezolvare |
|---|---|
| **Gravă.** Anularea unui import (butonul Stop, deconectarea, închiderea ferestrei) chiar în timpul apelului către bază putea lăsa rânduri fără fișiere: răspunsul procedurii vine după ce rândul este scris, iar la orice eroare fișierele erau șterse. La fel la salvarea unei măști | Apelul care scrie rândul nu mai poate fi anulat, iar la eșec fișierele rămân (un fișier fără rând doar ocupă loc). Teste noi; reverificat în aplicație prin oprirea unui import |
| **Medie.** Rădăcina de date era verificată o dată, după nume; un folder pus în locul ei după pornire era folosit fără întrebări (posibil doar cu o rădăcină mutată din configurare într-un loc în care alt cont poate scrie) | Folderul verificat este ținut deschis cât rulează aplicația și verificat prin handle; Windows refuză atunci redenumirea lui și a folderelor de deasupra. Test nou, care a prins și o primă variantă greșită a reparației |
| **Medie.** Verificarea drepturilor nu vedea regulile care dau doar drepturi „generice” (`GA`, `GW`) | Orice drept în afară de citire dat altui cont este refuzat; trei teste noi |
| **Medie.** Ce se desena în timpul unei salvări era marcat ca salvat fără să fi fost | Masca are o versiune; se marchează ca salvată exact versiunea copiată. Test nou |
| Un JPEG progresiv trunchiat era acceptat (decodorul raportează succes) | Un JPEG fără marcajul de sfârșit este respins; două teste |
| Decodarea folosea de 2–3 ori memoria anunțată (până la 473 MB pentru un JPEG progresiv de 40 MP) | Pixelii nu mai sunt copiați înaintea micșorării; comentariul din `DatasetRules` spune acum ce se folosește de fapt. **Memoria nu a fost măsurată din nou după reparație** |
| Alegerea altui proiect în timpul unei operații lăsa pagina goală până la Refresh | Lista de proiecte și bifa „arhivate” sunt dezactivate cât rulează ceva |
| Camera: închiderea putea arunca o excepție (și opri aplicația) sau aștepta la nesfârșit; formate neobișnuite de cadru | Închiderea nu mai aruncă și are limită de 3 s; cadrele care nu sunt de 8 biți cu 1, 3 sau 4 canale sunt ignorate. Închiderea a fost verificată ulterior cu camera reală (vezi „Camera reală”, mai jos) |
| Fișierul primea numele final înainte de a fi sigur pe disc | Se golește pe disc înaintea redenumirii |

Găsite de subagentul de teste unitare și reparate: un segment de pensulă cu un capăt la
coordonate uriașe nu desena nimic; după „Mark as OK” și înapoi, butoanele Save și Undo nu
mai urmăreau masca; texte compuse în cod în loc de resurse (prinse de testul de resurse).
În plus: o salvare refuzată la întrebarea „Save the mask?” nu mai pierde desenul (editorul
revine la imaginea respectivă).

Corecțiile de după review nu au mai trecut printr-un al doilea review independent; sunt
acoperite de testele noi, iar aplicația a fost pornită din nou după ele (import oprit la
jumătate, rădăcina ținută deschisă).

Lăsate așa, cu motiv (sunt și în `docs/dataset.md`):

- O legătură „hard” creată în folderul de date de cineva care poate deja scrie acolo este
  urmată. Cine poate scrie acolo este contul însuși sau un administrator.
- La marginea ROI-ului, conținutul din afara lui influențează cel mult un pixel al copiei.
- Schimbarea etichetei unei imagini mută imaginea între „OK” și „defect” fără să-i schimbe
  partea, deci proporția de test pe etichetă se poate abate; importurile următoare o
  corectează.
- Doi administratori care importă în același proiect în același moment pot pune două poze
  aproape identice în părți diferite (fiecare vede lista de la începutul importului său).
- Mai mult de 8 copii aproape identice ale aceleiași poze se pot împărți între părți (limita
  grupului; fără ea, piese identice fotografiate în aceeași poziție ar ajunge toate în aceeași
  parte).
- Fișierele rămase fără rând (aplicația închisă între scrierea fișierului și a rândului, sau
  un apel eșuat) nu sunt curățate de nimic; ocupă doar loc.

### Camera reală — verificată pe 2026-11-30, la cererea utilizatorului

Făcută după închiderea pasului, în clona `C:\Users\Tudoric\Desktop\Licenta` (adusă întâi la zi
cu `git pull`, la `9cd7144`), cu camera laptopului („USB2.0 HD UVC WebCam”, numărul 0, cadre
de 640×480). Aplicația a rulat pe o bază de probă (`LicentaVerifyCam`) și pe un folder de date
de probă (`data-verifycam`); amândouă, cu pozele făcute, au fost șterse la final. Nu s-a
schimbat cod.

| Verificare | Rezultat |
|---|---|
| Deschiderea camerei | Panoul apare după 1,4 s prima dată, apoi 0,1–0,9 s; câmpul „Camera no.” și butonul Camera devin inactive cât este deschisă |
| Previzualizarea curge | 11 din 11 capturi ale ferestrei, luate la 170 ms una de alta, diferă de cea dinainte; imaginea nu este neagră, este în poziția corectă și are culori naturale (privită într-o captură a ferestrei) |
| Interfața în timpul previzualizării | Apelurile de UI Automation răspund în cel mult 41 ms; procesul folosește circa 0,6% din procesor (20 de nuclee logice) |
| „Take picture” | După 0,4 s: „Added: 1…”; poza apare în listă (`camera-<data>-<ora>.png`, „OK · Test”); pe disc apar originalul 640×480 și copia de lucru 512×512 (completată cu negru sus și jos: 75% din suprafață are conținut) |
| Încă două poze | Adăugate; una recunoscută ca aproape-duplicat și ținută în aceeași parte; rezumatul arată 3 imagini, 1 în test; după repornirea aplicației lista este aceeași |
| Editorul | Poza aleasă din listă apare în editor |
| „Close camera” | Panoul dispare în 0,3 s; firele procesului scad de la 35 la circa 20 |
| Schimbarea paginii cu camera deschisă | Firele scad la fel; la întoarcere panoul este închis și camera se poate deschide din nou |
| Blocare cu camera deschisă | Camera se închide; după deblocare panoul este închis, fără mesaj de eroare |
| Deschis / închis de 5 ori la rând | Fără eroare; închiderea durează 0,3 s de fiecare dată |
| Număr de cameră greșit (3) | După 0,3 s: „The camera could not be opened…” |
| Închiderea ferestrei cu camera pornită | Procesul iese în 0,2 s; nu rămâne niciun `Licenta.exe` |
| Memorie, 50 s de previzualizare | Stabilă: 205–211 MB memorie de lucru, 223–228 MB privată, numărul de handle-uri nu crește |
| Logul | Nicio linie de avertizare sau de eroare de la cameră |

Neverificat: eliberarea dispozitivului a fost dedusă din dispariția firelor de citire și din
redeschiderea reușită, nu prin deschiderea camerei din alt program; ledul camerei nu a putut
fi privit din sesiune. Nu s-a încercat o a doua cameră, o cameră scoasă din USB în timpul
previzualizării și nici o cameră cu altă rezoluție.

Observații de la această probă, nereparate (de hotărât de utilizator):

- Numele pozei făcute cu camera folosește ora UTC (`camera-20261130-114413.png` pentru o poză
  făcută la 13:44, ora locală): `DatasetService.ImportFrameAsync`.
- Rezumatul scrie „1 images” pentru o singură imagine (`Dataset_Summary`).
- Cu panoul camerei deschis, pe o fereastră de circa 1240 de puncte lățime, coloana editorului
  rămâne îngustă: butoanele Brush se așază unul sub altul, iar suprafața de desen se micșorează.
  Totul rămâne folosibil.

### Rămas de verificat sau de știut

- **Aplicația nu a fost pornită pe `LicentaDb`** după migrarea 003 (vezi sus); interfața se
  conduce doar pe o bază de probă.
- Rădăcina de date reală, `%LOCALAPPDATA%\Licenta\data`, va fi creată la prima pornire a
  aplicației pe configurarea din repo; a fost verificat același mecanism pe un folder alăturat.
- Butonul „Add files” deschide dialogul corect, dar alegerea mai multor fișiere nu a putut fi
  condusă automat; importul a fost verificat prin „Add a folder” (același drum în cod după
  alegerea fișierelor).
- Importul prelucrează pozele pe rând; cu poze foarte mari (zeci de megapixeli) durează mai
  mult decât cele 24 ms pe poză măsurate aici.
- Desenul nesalvat se pierde fără întrebare la schimbarea proiectului din lista de proiecte
  (întrebarea apare doar la schimbarea imaginii).
- Suita C# nu a rulat pe Linux la acest pas (acolo SkiaSharp folosește pachetul
  `NativeAssets.Linux.NoDependencies`, adăugat pentru asta, dar neîncercat). Suita Python nu a
  fost rulată: `ml/` nu s-a schimbat.
- `SkiaSharp` și `OpenCvSharp4` conțin biblioteci native (libjpeg, libpng, libwebp, ffmpeg)
  pe care verificarea NuGet nu le acoperă. `OpenCvSharp4` 4.14.0.20261127 era publicat de 3
  zile la data pasului.
- ImageSharp nu a fost folosit: de la versiunea 3.2 cere o cheie de licență la build-ul de
  release.

## Ce s-a făcut la Pasul 3

Branch `pas-3-server-python`, adus în `master`. Lucrat într-o sesiune pornită direct pe
calculatorul utilizatorului (Windows), deci și verificat acolo.

- **Contractul** — `docs/api.md`, scris primul: cum este pornit procesul, token-ul, portul,
  regulile comune cererilor, codurile de eroare, endpoint-urile, joburile, limitele cunoscute
  și forma endpoint-urilor pentru pașii 5–8.
- **Serverul Python** — `ml/licenta_ml/server` (FastAPI + uvicorn, doar pe `127.0.0.1`):
  `GET /health`, `GET /gpu` (prin NVML, fără PyTorch și fără context CUDA), `POST /shutdown`,
  sistemul de joburi (unul singur activ, progres, anulare, ultimele 20 păstrate) și primul tip
  de job, `environment_check` (PyTorch instalat? poate folosi placa?). Fiecare cerere trece
  printr-un filtru: token comparat în timp constant, antetul `Host`, limita de mărime. Erorile
  au mereu același corp și nu repetă ce a primit serverul. `paths.py` validează căile relative
  la rădăcina de date (nefolosit încă de un endpoint; va păzi toate căile de la Pasul 5).
- **Pornirea și oprirea procesului** — `Licenta.Core/Ml`. `MlServerHost` ține ciclul de viață:
  oprit implicit; pornit la prima cerere (cererile simultane așteaptă aceeași pornire); ținut
  pornit cât există un „motiv” (`IMlServerLease`); oprit după `Ml:IdleShutdownMinutes` fără
  motive; repornit la cădere doar dacă cineva are nevoie de el; cel mult 3 eșecuri în 5 minute,
  apoi stare de eroare; oprit la ieșirea din aplicație. `ProcessMlServerLauncher` pornește
  efectiv procesul: token nou de 256 de biți la fiecare proces, dat prin variabilă de mediu;
  portul îl alege serverul și îl scrie pe ieșirea standard; pe Windows procesul este într-un
  Job Object, iar serverul se oprește și singur când i se închide intrarea standard.
- **Clientul** — `MlHttpChannel` (singurul loc care trimite HTTP: token, limite de timp și de
  mărime, erori → `MlServerException`) și `MlClient` (o metodă per endpoint; `RunJobAsync`
  pornește un job și îl urmărește până la capăt).
- **Interfața** — Dashboard: starea serverului și butonul „Verifică mediul ML” (pornește
  serverul, citește placa, rulează `environment_check`, cu progres și anulare). Deschiderea
  Dashboard-ului nu pornește serverul. Paginile Training și Inspection îl pornesc din timp, în
  fundal. 32 de texte noi, în engleză și română.
- **Instalare** — `ml/setup.ps1` creează `ml\.venv` și instalează totul cu verificare prin
  hash, din trei fișiere: `requirements-pip.lock`, `requirements.lock`,
  `requirements-torch.lock` (PyTorch 2.15.0 cu CUDA 13.2).
- **Configurare** — `appsettings.json` are secțiunile `Ml` (`IdleShutdownMinutes`,
  `StartupTimeoutSeconds`, `ServerDirectory`) și `Storage` (`DataRoot`), validate la pornire.
- **Teste** — C#: 1108 în total (646 la sfârșitul Pasului 2), din care 4 pornesc serverul
  Python real. Python: 217 (securitate, `/health` și `/gpu`, joburi, căi, setări, procesul
  real pornit ca de aplicație).

Cum s-a lucrat: contractul, toată partea C# din `Licenta.Core/Ml`, Dashboard-ul și testele de
integrare au fost scrise de sesiunea principală; un subagent Opus a scris serverul Python și
testele lui; un subagent Opus testele ciclului de viață (cu verificare prin mutații: 21 de
stricări intenționate ale codului, toate prinse de un test); un subagent Sonnet restul testelor
unitare C#, în worktree-uri separate; la final, un review independent făcut de alt subagent
Opus. Tot codul subagenților a fost citit de sesiunea principală.

### Abateri de la plan, trecute și în `docs/plan.md`

- Codul Python stă într-un singur pachet, `ml/licenta_ml/`, nu direct în `ml/server/`,
  `ml/models/` etc.: nume ca `server` sau `models` la nivelul de sus s-ar fi ciocnit cu alte
  pachete.
- Portul îl alege serverul, nu aplicația. Dacă aplicația ar alege dinainte un port liber, alt
  proces l-ar putea ocupa până pornește serverul și ar primi token-ul la prima cerere.
- Butonul „Verifică mediul ML” rulează și jobul `environment_check`, nu doar `/gpu`: placa
  văzută de NVML nu înseamnă că PyTorch o poate folosi.

### Verificat la Pasul 3 (pe Windows, 2026-11-30)

- Build al soluției: 0 erori, 0 avertismente.
- Teste C#: 1108 trec, 0 sărite, rulate cu `LICENTA_TEST_SQL` (LocalDB) și `LICENTA_TEST_ML`
  setate. Teste Python: 212 trec, 5 sărite (4 cer dreptul de a crea legături simbolice, pe
  care contul nu îl are; cazul echivalent cu joncțiuni rulează și trece; una cere lipsa
  PyTorch). Suita Python a fost repetată de peste 25 de ori.
- Dependențe: `pip-audit` pe cele trei fișiere de versiuni și `dotnet list package
  --vulnerable` pe cele trei proiecte, fără nicio vulnerabilitate cunoscută.
- `ml\setup.ps1` pe Windows PowerShell 5.1, complet: Python 3.12 ales (3.15, implicit pe
  calculator, este sărit corect), `torch 2.15.0+cu132 cuda available: True`. Instalarea de la
  zero a durat circa 150 s.
- Aplicația pornită pe o bază de probă (`LicentaVerify`, ștearsă la final), condusă prin UI
  Automation:

| Verificare | Rezultat |
|---|---|
| După login | Niciun proces Python; Dashboard: „ML server: Stopped”, „Not checked yet.” |
| „Verifică mediul ML” | Starting… după 0,2 s, Running după 0,9 s, gata în 4,5–6 s. Afișează „NVIDIA GeForce RTX 4060 Laptop GPU”, memoria video liberă, driver 617.42, CUDA 13.4 și „PyTorch 2.15.0+cu132 can use the graphics card (CUDA 13.2).” |
| Oprire după inactivitate | Cu `IdleShutdownMinutes` = 1: după un minut starea trece prin Stopping… în Stopped, cele două procese Python dispar, VRAM-ul revine (983 → 888 MiB; înainte de pornire 879) |
| Pornire din timp | Clic pe Training: procesul apare imediat, fără PyTorch încărcat; Dashboard-ul arată Running |
| Cădere fără „motiv” | Interpretorul oprit forțat: stare Stopped, fără repornire, fără mesaj de eroare |
| Cădere în timpul verificării | Serverul este repornit (există un motiv); verificarea se termină cu „Operația a eșuat. Detaliile sunt în log.” |
| Închidere forțată a aplicației | `Stop-Process -Force` în timpul unui job: procesele Python dispar în 0,1 s |
| Închidere normală (X) | Serverul primește `/shutdown`, iese cu codul 0; nu rămâne niciun proces |
| Anulare | Cancel în timpul „Loading PyTorch…”: fără mesaj de eroare, placa rămâne afișată |
| Română | Toate textele noi apar în română; data în formatul românesc |
| Mediu neinstalat | Cu `ServerDirectory` spre un folder gol: stare Error și „The ML environment is not installed. Run ml\setup.ps1, then try again.”; la fel după deschiderea paginii Training |

### Măsurători (pe calculatorul utilizatorului)

| Stare a procesului | RAM (working set) | VRAM în plus |
|---|---|---|
| Doar serverul (fără PyTorch) | 47 MB după încărcare, 79–84 MB după primele cereri; lansatorul mediului virtual încă 4 MB | 0 |
| PyTorch încărcat, fără context CUDA | circa 550 MB | 0 |
| Context CUDA creat | 680–780 MB | circa 100 MiB |

Timp de pornire până la primul răspuns: 0,6–1,0 s la cald; 1,3 s cu toate fișierele `.pyc`
șterse. Pornirea la rece (după repornirea calculatorului) nu a fost măsurată. Încărcarea
PyTorch durează circa 1,6 s; oprirea, 0,2–0,4 s.

### Ce a găsit review-ul independent și ce s-a făcut

Review-ul a atacat serverul real (socketuri brute, antete malformate, corpuri pe bucăți,
joncțiuni reale pentru `paths.py`), a pornit de 55 de ori lansatorul C# cu anulări la momente
aleatoare și a verificat apartenența proceselor la Job Object. Nimic critic sau grav. Fiecare
constatare a fost verificată înainte de reparație.

| Constatare | Rezolvare |
|---|---|
| **Medie.** Un alt cont de pe calculator putea bloca serverul fără token: 64 de conexiuni deschise și lăsate fără cerere nu expirau niciodată, iar aplicația primea doar `503` | O conexiune fără antet complet este închisă după 5 s (`protocol.py`), iar orice cerere refuzată își pierde conexiunea. Două teste pe serverul real, care pică fără reparație. Rămâne o limită, scrisă în `docs/api.md`: cine deschide mereu conexiuni noi poate ține serverul ocupat |
| **Medie, pentru Pasul 4.** Rădăcina de date implicită, `%ProgramData%\Licenta\data`, poate fi creată și scrisă de orice cont Windows | Nimic nu scrie încă acolo. Trecută ca cerință în `docs/plan.md` la Pasul 4 și ca întrebare pentru utilizator, mai jos |
| Un job rămânea activ pe server dacă interogarea lui eșua (și serverul putea fi oprit de temporizator cu jobul în lucru) | `RunJobAsync` anulează jobul și în acest caz; două teste |
| Cereri fără token puteau umple logul aplicației (fiecare produce linii în ieșirea serverului) | Cel mult 200 de linii pe minut de la server ajung în log; restul sunt numărate și raportate o dată |
| Testul Python care pica rar (`test_streamed_oversize_body_on_real_server`) | Cauza: Windows aruncă răspunsul `413` necitit când serverul închide conexiunea cât clientul încă trimite. Testul acceptă acum și acest caz și verifică în plus că nu s-a creat niciun job |
| Actualizarea `pip` din `setup.ps1` nu era verificată prin hash | `requirements-pip.lock`, cu hash-urile publicate pe PyPI |
| Nepotriviri între `docs/api.md` și cod (răspunsurile date de uvicorn înaintea filtrului, exemplele de versiuni, token-ul rămas în mediul lansatorului) | Documentul corectat |
| Testul de integrare presupunea că fiecare proces primește alt port | Verifică acum că token-ul diferă și că token-ul vechi este refuzat de procesul nou |

Găsite înainte de review, de subagentul de teste unitare, și reparate: starea unui job citită
dintr-un număr putea da o stare nedefinită, tratată ca „neterminat” la nesfârșit; un răspuns
200 care nu era JSON era acceptat; un caracter NUL în `Storage:DataRoot` tăia calea; o
anulare sosită în timpul cererii de pornire a unui job lăsa jobul activ pe server.
Găsit de subagentul Python la măsurători: procesul ieșea cu eroare de acces la memorie la
fiecare oprire cu urmărirea intrării standard pornită; reparat, cu test.

Corecțiile de după review nu au mai trecut printr-un al doilea review independent; sunt
acoperite de testele noi, iar aplicația a fost pornită din nou după ele (login, verificare,
oprire după inactivitate, închidere).

### Rămas de verificat sau de știut

- Pornirea la rece a serverului (imediat după repornirea calculatorului) nu a fost măsurată.
- Suita Python nu a rulat pe Linux la acest pas (acolo ar rula și cele 4 teste cu legături
  simbolice). `ml/setup.ps1` nu a fost încercat cu PowerShell 7 și nici cu Python 3.13.
- `requirements-torch.lock` este doar pentru Windows. În mediul cloud serverul și testele
  merg fără PyTorch (`environment_check` raportează atunci „neinstalat”).
- `Ml:ServerDirectory` din `appsettings.json` este `../../../../ml`: potrivit pentru rularea
  din folderul de build. La Pasul 9 (instalare) se schimbă pentru așezarea finală.
- NumPy nu este instalat; PyTorch dă un avertisment la încărcare, ascuns în `environment_check`.
  Va fi adăugat când un pas are nevoie de el (5 sau 6).
- Limitele scrise în `docs/api.md`, „Limite cunoscute”: disponibilitatea față de alt cont
  local; clientul nu verifică identitatea serverului dincolo de portul citit de la procesul
  copil.
- Un worktree al unui subagent a rămas în `.claude/worktrees/agent-a273a184f57f657a8` (era
  blocat de sesiune la curățenie), cu branch-ul local `worktree-agent-a273a184f57f657a8`.
  Conținutul lui este deja în `master`; se poate șterge cu `git worktree remove -f -f` și
  `git branch -D`. Folderul este ignorat de git.

## Ce s-a făcut la Pasul 2

Branch `pas-2-schelet-interfata`, adus în `master`. Lucrat într-o sesiune pornită direct pe
calculatorul utilizatorului (Windows), deci și verificat acolo.

- **Baza de date** — migrarea `002_users_admin.sql` (contract în `docs/auth.md`): proceduri
  pentru lista de utilizatori, activare / dezactivare, resetarea parolei, deblocare, și
  preferințele per utilizator (`dbo.UserPreferences`). Toate citesc rolul din sesiune. Un Admin
  nu își poate dezactiva contul și nu își poate reseta parola pe această cale, deci rămâne
  mereu cel puțin un Admin activ, inclusiv când doi administratori se dezactivează unul pe
  altul în același moment (verificat cu un test). `SchemaInfo.ExpectedVersion` este 2.
- **`Licenta.Core`** — `IUserAdminService`, `IUserPreferencesService`,
  `IAuthService.CheckSessionAsync`; view-model-uri pentru toate ecranele (CommunityToolkit.Mvvm),
  fără tipuri WPF; `NavigationPolicy` (singurul loc cu regula rol → pagini); `UiOptions`,
  `InactivityMonitor`, `TextKeys`.
- **`Licenta`** — ferestrele vechi au fost înlocuite de `Views/` în stil WPF-UI: login, prim
  administrator, fereastra principală cu meniu lateral și opt pagini, ecran de blocare.
  Pornirea folosește `Microsoft.Extensions.Hosting`, cu un set de servicii per fereastră, ca
  nimic dintr-o autentificare să nu rămână pentru următoarea.
- **Limbă și temă** — se schimbă din Settings fără repornire și se păstrează în baza de date,
  per utilizator. Ecranul de login folosește valorile din `appsettings.json`. Limba curentă nu
  mai stă în cultura firului (cauza bug-ului de la Pasul 1), ci în `Resources/Texts.cs`.
- **Blocare** — după `Ui:AutoLockMinutes` (implicit 15, permis 1–60) fără tastatură sau mouse,
  sau la cerere. Conținutul este ascuns și se cere parola contului; deblocarea este un login
  nou, cu aceleași limite de încercări. Cât timp nu este blocată, aplicația întreabă serverul
  o dată pe minut dacă sesiunea mai este validă și revine la login dacă nu mai este.
- **Pagina Users** — listă (cu starea „autentificare în pauză”), cont nou, dezactivare cu
  confirmare, activare, resetare parolă, deblocare. **Settings** — limbă, temă, schimbarea
  parolei proprii.
- **Texte** — toate în resurse, engleză și română (106 chei). Niciun text vizibil nu este scris
  în XAML sau C#; un test verifică asta citind fișierele sursă.
- **Teste** — 646 în total (209 la sfârșitul Pasului 1): unitare pentru view-model-uri, servicii,
  politica de navigare și setări; de integrare pentru procedurile din 002, inclusiv cele scrise
  după review; teste care citesc fișierele de resurse și XAML.
- **Testele de integrare rulează acum și pe Windows**, pe o instanță LocalDB
  (`tools/test-sql.ps1`), fără Docker și fără a atinge `localhost\SQLEXPRESS`.

Cum s-a lucrat: contractul și view-model-urile au fost scrise de sesiunea principală; un
subagent Opus a scris migrarea 002 și testele ei de integrare, un subagent Sonnet testele
unitare, fiecare în worktree separat; interfața WPF a fost scrisă și verificată în aplicația
pornită de sesiunea principală; la final, un review independent făcut de un alt subagent Opus.

### Verificat la Pasul 2 (pe Windows, 2026-11-29 și 30)

- Build al soluției: 0 erori, 0 avertismente. Niciun pachet cu vulnerabilități cunoscute
  (`WPF-UI` 4.3.0, `CommunityToolkit.Mvvm` 8.4.2, `Microsoft.Extensions.Hosting` 10.0.15,
  toate cu versiune fixată).
- Teste: 646 trec, 0 sărite, cu testele de integrare rulate efectiv pe LocalDB (motorul SQL
  Server 2025 Express). Fără `LICENTA_TEST_SQL`: 562 trec și 53 sunt sărite. Două dintre ele au fost încercate și pe variante stricate intenționat
  ale migrării (fără reverificarea sub blocare; cu secrete puse într-o interogare) și pică
  acolo, deci nu trec în gol.
- `db/setup.ps1` pe `localhost\SQLEXPRESS`, cu Windows PowerShell 5.1: bază nouă cu 001 și 002
  aplicate; și drumul real, o bază aflată la schema 1 adusă la 2 (toate cele 14 proceduri au
  protecția nouă, indexul este recreat); a doua rulare nu mai aplică nimic.
- Aplicația pornită pe o bază de probă (`LicentaVerify`, ștearsă la final), condusă prin UI
  Automation, cu capturi doar ale ferestrei ei:

| Verificare | Rezultat |
|---|---|
| Prim administrator | Validările (câmpuri goale, nume scurt, parole diferite, parolă scurtă) dau fiecare mesajul ei; după creare apare login-ul cu „The administrator account was created” |
| Login | Câmpuri goale, parolă greșită, cont inexistent (același mesaj); parola corectă deschide fereastra principală în circa 0,7 s; câmpul de parolă este gol după fiecare încercare |
| Navigare ca Admin | Toate cele opt pagini se deschid din meniu |
| Navigare ca Operator | Meniul conține doar Dashboard, Inspection, History, Settings |
| Users | Cont nou cu toate validările, nume duplicat refuzat; butoanele sunt inactive fără selecție și pe propriul rând; dezactivare cu dialog de confirmare (Cancel nu schimbă nimic), activare, resetare de parolă (parola veche nu mai merge, cea nouă merge) |
| Blocarea și parolele tastate | O schimbare de parolă completată, dar netrimisă, urmată de blocare și deblocare: câmpurile sunt goale („Fill in all the fields”); fără blocare, aceeași completare schimbă parola |
| Pauză și deblocare | După 5 parole greșite, a 6-a încercare: „Too many failed attempts… 59 second(s)”; și parola corectă este refuzată; în Users contul apare „în pauză”; după Unlock se poate autentifica |
| Limbă | Schimbată în Settings, toată fereastra trece pe română pe loc (meniu, bara de titlu, pagină, numele temelor); datele din listă se formatează ca în limba aleasă |
| Temă | Deschisă / închisă, aplicată pe loc |
| Preferințe per utilizator | După repornire, login-ul este în limba din configurare, iar după autentificare se aplică limba și tema salvate ale contului |
| Schimbarea parolei proprii | Parolă curentă greșită, parole diferite, câmpuri goale, apoi reușită |
| Blocare automată | Cu `AutoLockMinutes` = 1, aplicația s-a blocat după un minut fără tastatură și mouse; meniul și paginile nu mai sunt accesibile; parola greșită este refuzată, cea corectă deblochează |
| Blocare la cerere | Butonul Lock; după schimbarea parolei, deblocarea cere parola nouă |
| Sesiune încheiată de server | Sesiunea operatorului a fost revocată direct în bază; în 54 de secunde aplicația a revenit la login cu „Your session has ended” |
| Deconectare și închidere | Sign out duce la login, în limba și tema din configurare; închiderea din X oprește procesul și nu lasă nicio sesiune deschisă pe server |
| Erori la pornire | Schemă veche, bază inaccesibilă (după 5 s), secțiune `Ui` invalidă, limbă necunoscută: fiecare cu mesajul ei, în fereastra în stilul aplicației, în engleză și în română; procesul se închide după OK |

### Ce a găsit review-ul independent și ce s-a făcut

Review-ul a rulat suita completă, a atacat procedurile ca un cont care are doar rolul
`licenta_app` și a citit tot codul nou. Fiecare constatare a fost verificată înainte de
reparație; pentru primele trei există acum teste care pică pe varianta veche a migrării.

| Constatare | Rezolvare |
|---|---|
| **Gravă.** Un token de Admin furat își putea șterge singur contorul de încercări (`usp_Users_Unlock` pe propriul cont), deci putea încerca parole la nesfârșit prin schimbarea parolei | Deblocarea propriului cont este refuzată, în bază și în serviciu; butonul este inactiv pe propriul rând |
| Interblocări reale (eroarea 1205) între dezactivare / resetare și apelurile făcute în același moment de contul țintă: verificarea sesiunii, deconectarea | Trei cauze, toate reparate: sesiunile se revocă înaintea modificării din `Users`; indexul `IX_Sessions_UserId` nu mai include `RevokedAt`; `usp_Session_Get` nu mai citește și modifică același rând într-o singură instrucțiune. Un test rulează apelurile simultan de 60 de ori: înainte circa 36 de erori pe rulare, acum niciuna. În plus, clientul repetă o dată un apel ales ca victimă |
| Orice membru al rolului aplicației putea opri toate autentificările, apelând o procedură într-o tranzacție ținută deschisă. Problema exista și în procedurile de la Pasul 1 | Toate cele 14 proceduri din `app` refuză să ruleze într-o tranzacție a apelantului, inclusiv una implicită; cele din 001 sunt recreate în 002 pentru asta |
| `usp_Users_Unlock` și `usp_Users_Create` nu verificau din nou apelantul sub blocare | Verifică, la fel ca dezactivarea și resetarea |
| Parolele tastate în paginile Users și Settings rămâneau în câmpuri după blocare | Câmpurile se golesc când pagina este ascunsă; verificat în aplicație |
| O sesiune nouă putea rămâne deschisă pe server dacă fereastra se închidea în timpul deblocării sau al încărcării preferințelor la login | Sesiunea este închisă în ambele cazuri; teste noi |
| O salvare de preferințe eșuată neașteptat le-ar fi oprit pe următoarele | Lanțul de salvări nu mai depinde de rezultatul celei dinainte |
| Text greșit în română („secundă(e)”) | Corectat |
| Testele de resurse puteau fi păcălite (proprietăți atașate, texte în binding, view-model-uri) | Extinse; test nou pentru bucla de verificare a sesiunii |

Corecțiile nu au mai trecut printr-un al doilea review independent; sunt acoperite de testele
noi (646 de teste trec în total) și au fost citite de sesiunea principală.

Nereparat, cu motiv: review-ul nu a pornit interfața și nu a încercat valori neobișnuite ale
parametrilor dincolo de testele existente; acestea rămân acoperite doar de testele de apel
direct scrise la implementare.

### Rămas de verificat sau de știut

- **Meniul lateral nu poate fi acționat prin UI Automation** (elementele WPF-UI nu oferă
  „Invoke”); cu mouse-ul și tastatura merge. La verificare s-au folosit clicuri reale. Contează
  doar pentru cititoare de ecran și pentru teste automate de interfață.
- Aspectul a fost verificat pe capturi la o singură rezoluție (scalare 150%). Pe alt ecran,
  utilizatorul este cel care vede dacă ceva arată nepotrivit.
- Cazul „Windows în română, aplicația în engleză” nu mai depinde de cultura sistemului, dar nu
  a fost încercat pe un Windows în română.
- Interblocările au fost verificate prin test pentru: doi administratori care se dezactivează
  reciproc; dezactivare sau resetare în același moment cu verificarea sesiunii, salvarea
  preferințelor și deconectarea contului țintă. Față de login și schimbarea parolei proprii
  sunt excluse doar prin ordinea blocărilor, nu printr-un test.
- Un Admin ținut în pauză de încercări repetate nu se mai poate debloca singur: îl deblochează
  alt Admin sau administratorul bazei (`db/tools/unlock-user.sql`).

## Verificarea pe Windows (Pasul 1) — făcută pe 2026-11-29

Rulată pe calculatorul utilizatorului (Windows 11, .NET SDK 10.0.403, Windows PowerShell 5.1,
SQL Server 2025 Express, `master` la `050fd59`), dintr-o sesiune pornită local în folderul
repo-ului. Interfața a fost condusă automat prin UI Automation din PowerShell (`x:Name` din
XAML este `AutomationId`), cu capturi doar ale ferestrei aplicației.

**Aplicația a fost verificată pe o bază de probă, `LicentaVerify`, nu pe `LicentaDb`.** Motiv:
la început sesiunea nu a avut voie să șteargă `LicentaDb`, iar primul administrator al bazei
reale trebuie creat de utilizator, cu parola lui. `LicentaVerify` conținea un singur
cont de test și a fost ștearsă la cererea utilizatorului, după reverificarea bug-ului de limbă.

| Nr. | Verificare | Rezultat |
|---|---|---|
| 1 | `db/setup.ps1` pe PowerShell 5.1, cu autentificare Windows | Trece pe `LicentaVerify`: „Applied 001_auth.sql”, „Schema version: 1”, „Users exist: no”, Query Store oprit; a doua rulare nu mai aplică nimic. Apoi `-Reset` pe `LicentaDb`: confirmarea greșită răspunde „Confirmation did not match. Nothing was changed.” (cod 1), cea corectă șterge, recreează și aplică migrarea (cod 0) |
| 2 | Build și teste | Build 0 erori, 0 avertismente. Teste: 182 trec, 24 sărite (cele de integrare, cum era așteptat). Niciun pachet vulnerabil |
| 3 | Fereastra de prim administrator | Apare pe baza goală. Nume de 2 caractere, parolă de 9 caractere, parolă egală cu numele și parole diferite sunt refuzate, fiecare cu mesajul ei |
| 3 | Login și fereastra principală | După creare apare login-ul. Parola corectă deschide fereastra principală: „Signed in as VerifyAdmin (Administrator)” |
| 3 | Deconectare și închidere | „Sign out” duce la login. Închiderea ferestrei principale sau a celei de login închide procesul; nu rămâne `Licenta.exe` |
| 3 | Pauza după încercări greșite | 5 parole greșite: „Incorrect username or password.”; a 6-a: „Too many failed attempts. Try again in 1 minute(s).”. Și parola corectă este refuzată în timpul pauzei; după 60 de secunde login-ul merge. Un nume inexistent primește același mesaj ca o parolă greșită |
| 3 | Majuscule | Login cu `verifyadmin` reușește, iar fereastra arată `VerifyAdmin`, cum a fost creat |
| 3 | Focus și Enter | Cursorul este în câmpul de utilizator la deschidere și după deconectare. Tasta Enter apasă butonul |
| 3 | Fereastra nu îngheață | Login-ul durează circa 350 ms; în acest timp apelurile de UI Automation către fereastră răspund în sub 2 ms și bara de progres este afișată, deci firul de interfață nu este blocat |
| 4 | Limba română | La prima rulare a picat (vezi bug-ul de mai jos). După reparație trece: login, mesaje de eroare, fereastra principală, login-ul după deconectare și mesajele de la pornire sunt în română; în engleză totul rămâne în engleză |
| 5 | Logul | Există în `%LOCALAPPDATA%\Licenta\logs`. Nu conține parole, hash-uri sau numele tastat la eșecuri (doar „Login failed.”). Nici tabelele bazei nu conțin numele tastat sau parole |
| 6 | Baza de date inaccesibilă | Cu o instanță inexistentă în connection string: după 5 secunde apare „Cannot reach the database…”, fără altă fereastră, apoi procesul se închide; detaliul este doar în log. Oprirea reală a serviciului SQL Server nu a fost încercată (cere drepturi de administrator) |

Verificat în plus: cu `LicentaDb` cea veche (fără `dbo.SchemaVersion`) aplicația arată „The
database must be updated… Run db/setup.ps1” și se închide.

### Bug găsit și reparat: în română doar prima fereastră era tradusă

Cu `Ui:Language = ro`, fereastra deschisă la pornire avea textele din XAML în română, dar
mesajele de eroare din cod apăreau în engleză („Fill in all the fields.”, „Too many failed
attempts…”), iar ferestrele deschise ulterior (fereastra principală, login-ul după
deconectare) erau complet în engleză.

Cauza: `App.ApplyCulture` era apelată din metode `async` (`OnStartup`, `StartAsync`).
`CultureInfo.CurrentUICulture` este o valoare `AsyncLocal`, deci schimbarea se pierdea la
ieșirea din metoda `async`, iar WPF rescria pe firul de interfață cultura sistemului (`en-US`
pe acest calculator). Doar codul rulat în continuarea lui `StartAsync` vedea cultura setată.
Pe un Windows în română efectul ar fi fost invers.

Reparație (`Licenta/App.xaml.cs`): `OnStartup` nu mai este `async`. Logul, configurarea, limba
și serviciile se pregătesc în metoda sincronă `Configure()`; doar verificarea bazei de date și
prima fereastră au rămas pe calea asincronă. Reverificat pe Windows în ambele limbi, inclusiv
mesajele de la pornire pentru bază inaccesibilă, configurare invalidă și schemă veche.
**De ținut minte la Pasul 2:** limba se schimbă doar din cod sincron, pe firul de interfață.
Cazul invers (Windows în română, aplicația în engleză) nu a putut fi încercat aici.

Modificarea a trecut printr-un review independent (subagent Opus): fără probleme la reparație.
A semnalat un caz vechi din `FailStartup`: dacă afișarea mesajului de eroare ar fi eșuat,
`Shutdown()` nu mai era apelat și procesul rămânea pornit fără fereastră. Acum `Shutdown()`
este într-un `finally`. După aceasta: build 0 erori, 0 avertismente; 182 de teste trec, 24
sărite; niciun pachet vulnerabil. De reținut din review: `CultureInfo.CurrentCulture`
(formatul numerelor și al datelor) urmează în continuare sistemul, nu limba aplicației.

### Baza reală

`LicentaDb` a fost recreată pe 2026-11-29 și adusă la schema 2 pe 2026-11-30, la închiderea
Pasului 2, cu `db\setup.ps1` (doar migrarea 002, fără ștergere). În acel moment avea deja un
cont, creat de utilizator după Pasul 1; contul a rămas neatins, iar aplicația pornește pe ea
direct la ecranul de login. **Baza este cea reală: nu se șterge fără o confirmare nouă.**

## Ce s-a făcut la Pasul 1

Branch `pas-1-autentificare`, adus în `master`.

- **Proiectare nouă a autentificării** (`docs/auth.md`): baza de date nu are încredere în
  client. Ea verifică parola, emite sesiunea și citește rolul din sesiune. Clientul nu
  primește niciodată hash-ul parolei.
- **`db/`**: migrarea `001_auth.sql` (7 tabele, 8 proceduri în schema `app`, ajutătoare în
  schema `internal`, rolul `licenta_app` doar cu EXECUTE pe `app`), `setup.ps1` (creează baza
  și aplică migrările, fără `sqlcmd`), `tools/unlock-user.sql`.
- **`Licenta.Core`** (fără WPF): `AuthService`, `SessionContext`, `AppStateService`, accesul
  la date doar prin proceduri stocate, BCrypt pe fir de fundal, reguli de nume și parolă,
  validarea conexiunii.
- **`Licenta`** (WPF): pornire cu configurare, log în fișier și tratare globală a excepțiilor;
  fereastra de prim administrator; login refăcut; fereastră principală minimă cu deconectare;
  texte în resurse, engleză și română.
- **`Licenta.Tests`**: 209 teste, din care 27 de integrare pe SQL Server real, rulate ca un
  cont care are doar rolul `licenta_app`.
- Versiunile pachetelor fixate în `Directory.Packages.props`; avertismentele sunt erori, iar
  build-ul pică la un pachet cu vulnerabilitate cunoscută (`Directory.Build.props`).

Cum s-a lucrat: contractul a fost scris întâi, apoi trei subagenți în paralel (Opus pentru
SQL, Opus pentru servicii și teste, Sonnet pentru WPF), apoi un review independent făcut de
un al patrulea subagent Opus, care a atacat efectiv procedurile pe SQL Server-ul din
container. Tot codul a fost citit și de sesiunea principală.

### Verificat în mediul cloud

- Build al întregii soluții: 0 erori, 0 avertismente.
- Teste: 209 trec cu SQL Server Express 2022 în container; fără el, 182 trec și 24 sunt
  sărite (o teorie sărită se numără o dată, de aici 206 în loc de 209).
- Niciun pachet cu vulnerabilități cunoscute.
- `db/setup.ps1` cu PowerShell 7 pe Linux, prin autentificare SQL: creare, rulare repetată,
  `-Reset` cu confirmare greșită și corectă, migrare stricată anulată complet.

### Ce a găsit review-ul independent și ce s-a făcut

| Constatare | Rezolvare |
|---|---|
| Dovada parolei și token-urile ajungeau în planurile de execuție păstrate de SQL Server (Query Store, în fișierul bazei) | Secretele sunt transformate în hash în variabile locale; un test le caută în Query Store și în memoria de planuri. Testul pică pe varianta veche și trece pe cea nouă |
| Jurnalul putea fi umplut fără limită de apeluri neatribuibile | Fără rânduri pentru astfel de apeluri; curățenie după `AuditRetentionDays` |
| Numele tastat (posibil o parolă scrisă în câmpul greșit) rămânea în bază și în log | Contorul folosește un hash al numelui; clientul nu mai loghează numele la eșec |
| `TrustServerCertificate=True` acceptat pentru orice server | Acceptat doar pentru un server de pe același calculator |
| Un salt cu cost BCrypt 31 putea bloca procesorul unui client zile întregi | Cost limitat la 10–16 în bază și pe client |
| „Parolă greșită” la schimbarea parolei în timpul pauzei | Stare separată „în pauză” |
| Blocare exclusivă de tabel la fiecare apel de creare a primului Admin | Verificare fără blocare întâi |

Corecțiile nu au mai trecut printr-un al doilea review independent; au fost verificate prin
testele noi și citite de sesiunea principală.

### Limite cunoscute, acceptate și documentate în `docs/auth.md`

- Cine repetă încercările poate ține un cont în pauză; deblocarea o face un Admin din pagina
  Users sau, dacă singurul Admin este cel ținut în pauză, administratorul bazei
  (`db/tools/unlock-user.sql`).
- Dovada parolei ține loc de parolă până la schimbarea ei, deci nu trebuie să ajungă nicăieri.
- Un cont Windows administrator al SQL Server poate face orice; pe calculatorul de
  dezvoltare acesta este contul utilizatorului.
- Sesiunea expiră pe server după 60 de minute fără activitate. Interfața se blochează mai
  devreme (implicit 15 minute) și, cât nu este blocată, verifică sesiunea o dată pe minut.
- Blocarea este făcută de interfață; un client modificat o poate ocoli. Limita reală rămâne
  expirarea sesiunii pe server.
- Parola pusă de un Admin (cont nou, resetare) îi este cunoscută acelui Admin; nu există încă
  obligația de a o schimba la primul login.

### Cele 11 probleme din codul inițial de login

Toate sunt închise, cu o precizare la a cincea:

1. Rolul modificabil pe lângă aplicație — drepturi doar de EXECUTE, rol citit din sesiune.
2. Aflarea conturilor existente — comportament identic, salt fals pentru nume inexistente.
3. Ocolirea limitei prin cereri paralele — încercarea se numără înainte de verificare.
4. Mesajul de eroare brut pe ecran — mesaje generice, detaliul doar în log.
5. Blocarea contului de Admin — nu mai există blocare definitivă; rămâne limita descrisă mai
   sus.
6. Rolul pierdut după login — `ISessionContext`.
7. Rolul implicit `User` — enum `Role`, constrângere în tabel, fără valoare implicită.
8. BCrypt pe firul de interfață — rulează pe fir de fundal (confirmat pe Windows).
9. Nume tăiat la 50 de caractere — respins; se folosește numele din bază.
10. Încercări care nu expiră — expiră după 15 minute.
11. Hash creat în afara aplicației — nu mai e cazul; conturile se creează doar prin aplicație.

## Decizii luate

| Decizie | Motiv |
|---|---|
| Se păstrează proiectul și numele `Licenta`; alături `Licenta.Core`, `Licenta.Tests`, `ml/`, `db/`, `docs/` | Există deja cod în repo |
| .NET 10, WPF + WPF-UI, MVVM | Interfața trebuie să fie .NET; .NET 10 este versiunea deja folosită |
| `Licenta.Core` fără WPF, cu servicii și view-model-uri | Doar codul fără WPF poate fi testat pe Linux |
| `SqlClient` + proceduri stocate, fără ORM | Aplicația primește doar EXECUTE, fără drepturi pe tabele |
| Baza de date verifică parola și emite sesiunea | Clientul se conectează direct la SQL Server, deci nu poate fi de încredere |
| Migrări SQL numerotate, câte tabele cere fiecare pas | Nu se proiectează tabele pentru funcții care încă nu există |
| Bază de date nouă, creată din scripturi | Scriptul vechi al tabelei `Users` s-a pierdut |
| Texte prin `Texts.Get` și `{loc:Loc Cheie}`, fără generatorul din Visual Studio | Trebuie să meargă și cu `dotnet build` |
| Server ML în Python (FastAPI) pe `127.0.0.1` | Modelele din schemă există doar în ecosistemul Python |
| Serverul ML pornește la cerere și se oprește după `Ml:IdleShutdownMinutes` fără activitate (decis 2026-11-30, la cererea utilizatorului) | Cu PyTorch și CUDA încărcate ține sute de MB de RAM și VRAM și nu lasă placa NVIDIA a laptopului să intre în economie, chiar fără nimic de făcut |
| Fiecare produs / linie este un „proiect” separat | Aplicația trebuie să fie generală |
| Engleză implicit, română din setări | Cerința utilizatorului |
| Modele mici, antrenate pe rând, precizie mixtă | GPU țintă: RTX 4060 de laptop |
| Set fix de test izolat și meta-model pe predicții out-of-fold | Altfel acuratețea măsurată iese fals de mare |
| Un branch per pas, apoi `master` adus la zi și push, fără a întreba | Utilizatorul vrea ca rezultatul să apară direct în repo |
| Cod și comentarii noi în engleză | Decizia sesiunii, se poate schimba la cerere |
| View-model-urile comunică cu interfața doar prin interfețe din `Licenta.Core/Ui` | Pot fi testate fără WPF, deci și pe Linux |
| Limba curentă stă într-un câmp static (`Texts`), nu în cultura firului | Cultura firului se pierde în cod asincron (bug-ul de la Pasul 1) |
| Preferințele (limbă, temă) stau în baza de date, per utilizator | Urmează utilizatorul pe orice calculator |
| Deblocarea este un login nou pentru același cont | Parola o verifică tot baza de date, cu aceleași limite de încercări |
| Câmpurile de parolă sunt `PasswordBox`-ul standard din WPF, nu cel din WPF-UI | Nu ține parola într-o proprietate legată și nu o arată prin UI Automation |
| Un set de servicii (scope) per fereastră | Nimic dintr-o autentificare nu rămâne pentru următoarea |
| Tot codul Python într-un singur pachet, `licenta_ml` | Nume ca `server` sau `models` la nivelul de sus se pot ciocni cu alte pachete |
| Portul serverului ML îl alege serverul și îl anunță pe ieșirea standard | Un port ales dinainte de aplicație poate fi ocupat de alt proces, care ar primi token-ul |
| Token nou la fiecare proces al serverului, dat prin variabilă de mediu | Linia de comandă a unui proces poate fi citită de alte conturi |
| Serverul moare odată cu aplicația prin trei căi: oprire normală, intrarea standard închisă, Job Object | Niciuna singură nu acoperă toate felurile în care poate dispărea aplicația |
| Joburile rulează pe un fir din procesul serverului, unul singur activ | Modelul de inspecție va sta în același proces; tot VRAM-ul se eliberează doar la oprirea procesului |
| `MlServerHost` este singleton și trăiește peste autentificări | Procesul ține de aplicație, nu de utilizatorul autentificat |
| Dependențele Python sunt instalate doar cu verificare prin hash | Cerința de securitate a proiectului |
| Datele (poze, modele) sunt ale unui singur cont Windows; rădăcina de date implicită devine `%LOCALAPPDATA%\Licenta\data` (decis de utilizator pe 2026-11-30; se aplică la Pasul 4) | În `%ProgramData%` orice cont poate crea și scrie foldere; în `%LOCALAPPDATA%` are acces doar contul care folosește aplicația |
| Baza de date păstrează chei (GUID-uri) pentru fișiere, nu căi | O cale păstrată în bază ar putea fi scrisă de alt client și urmată pe alt calculator |
| Prelucrarea imaginilor cu SkiaSharp, în `Licenta.Core`; OpenCvSharp4 doar pentru cameră | Trebuie să poată fi testată pe Linux; ImageSharp cere cheie de licență |
| Masca se desenează la 512×512, peste copia de lucru | Este geometria pe care o văd modelele |
| ROI-ul și procentul de test nu se mai schimbă după ce proiectul are imagini (procentul: deloc după creare) | Copiile de lucru, măștile și setul de test existente ar deveni nepotrivite |
| Partea unei imagini (antrenare / test) o decide aplicația, o singură dată; baza de date doar interzice schimbarea ei | Decizia are nevoie de amprenta imaginii; regula care contează (setul de test nu se schimbă) trebuie să țină indiferent de client |
| Tipurile de defecte nu se șterg, doar se dezactivează | Numărul lor apare în măștile deja desenate |
| La scrierea unui rând care are fișiere: fișierul întâi, apelul către bază nu se anulează, iar la eșec fișierele rămân | Un rând fără fișiere este o imagine stricată; un fișier fără rând doar ocupă loc |
| Folderul de date este ținut deschis de aplicație cât rulează | Ce a fost verificat la pornire nu poate fi înlocuit după aceea |
| Testele de integrare pe Windows rulează pe LocalDB | SQL Server Express acceptă implicit doar autentificare Windows; LocalDB acceptă și conturi SQL și nu cere drepturi de administrator |

## Cerințe ale utilizatorului de ținut minte

- Se lucrează pe pași. „Fă pasul N” pornește pasul N; la final se așteaptă o cerere nouă.
- Commit și push automat la finalul fiecărei etape, inclusiv în `master`; utilizatorul nu
  vrea să facă nimic manual în git. Reconfirmat pe 2026-11-29: toate commit-urile și
  push-urile necesare se fac fără a mai întreba și nu se lasă commit-uri doar locale.
- Codul trebuie să fie foarte bine optimizat și foarte sigur (regulile sunt în `CLAUDE.md`).
- Se lucrează cu subagenți; utilizatorul a cerut explicit confirmarea acestui lucru.
- Ținta de acuratețe este peste 99% dacă este posibil; nu se poate garanta dinainte.
- Modulul de evaluare a datasetului (Pasul 5) verifică numărul și calitatea pozelor și
  blochează antrenarea când datele sunt insuficiente.
- **Baza de date de pe calculatorul utilizatorului:** pe 2026-11-29 a autorizat ștergerea și
  recrearea `LicentaDb` (conținea doar tabela `Users`). Autorizarea acoperea doar Pasul 1 și a
  fost folosită în aceeași zi: baza a fost recreată. De acum nu se mai șterge fără o
  confirmare nouă.
- Calculatorul utilizatorului: Windows 11, RTX 4060 de laptop, SQL Server Express
  (`localhost\SQLEXPRESS`), repo-ul clonat local în folderul `Licenta`.

## Mediul de lucru

- Sesiunile cloud nu se pot conecta la calculatorul utilizatorului: folderul `Licenta` apare
  în lista de Remote Control, dar calculatorul nu îl oferă sesiunilor cloud (cauză
  nedeterminată). Verificările de pe Windows se fac într-o sesiune pornită direct pe acel
  calculator, în folderul repo-ului.
- Mediul Python este în `ml\.venv` (ignorat de git), creat cu `ml\setup.ps1`. Testele C# care
  pornesc serverul real cer `LICENTA_TEST_ML` (calea folderului `ml`).
- Verificarea serverului ML în aplicație: în `appsettings.Local.json` de lângă executabil se
  pune `Ml:IdleShutdownMinutes` = 1, ca oprirea să poată fi așteptată. Procesele serverului se
  găsesc cu `Get-CimInstance Win32_Process -Filter "Name = 'python.exe'"` și linia de comandă
  care conține `licenta_ml.server`; sunt două (lansatorul mediului virtual și interpretorul).
- Generarea unui fișier de versiuni cu `pip-compile --generate-hashes` pentru PyTorch descarcă
  toate variantele pachetului: circa 21 GB în `%LOCALAPPDATA%\pip-tools\Cache`, care trebuie
  șters după aceea.
- Scripturile trimise ca text către Git Bash din unealta sesiunii pierd o bară inversă din
  două și se strică la apostrofuri; fișierele cu astfel de conținut se scriu direct, nu prin
  heredoc.
- Într-o sesiune locală pe Windows, ștergerea unei baze de date și push-ul pot fi blocate de
  verificarea de siguranță a sesiunii până când utilizatorul le cere explicit în conversație;
  după cererea lui au trecut amândouă. Verificările de interfață se pot automatiza cu UI
  Automation.
- **Sunt două clone ale repo-ului pe calculator.** Pașii 0–3 au fost lucrați în
  `C:\Users\Tudoric\Desktop\Licenta`; Pasul 4 în `C:\Users\Tudoric\source\repos\Licenta`
  (sesiunea a fost pornită acolo și nu a avut voie să se mute). Amândouă urmăresc același
  repo de pe GitHub; cea în care nu s-a lucrat trebuie adusă la zi cu `git pull` înainte de a
  fi folosită. Clona din `source\repos` are mediul Python fără PyTorch
  (`ml\setup.ps1 -SkipTorch`); pentru antrenare se rulează acolo `.\ml\setup.ps1`.
  Clona de pe Desktop a fost adusă la zi pe 2026-11-30 (fast-forward la `9cd7144`) și are
  mediul Python complet, cu PyTorch, de la Pasul 3; după pull, build-ul are 0 erori și 0
  avertismente, iar suita C# trece acolo cu `LICENTA_TEST_SQL` și `LICENTA_TEST_ML` setate
  (1983 trec, 3 sărite).
- Elementele meniului lateral au id-urile `NavDashboard`, `NavProjects`, `NavDataset`,
  `NavTraining`, `NavInspection`, `NavHistory`, `NavUsers`, `NavSettings` (se caută direct în
  fereastră; id-ul `Navigation` nu apare în arborele UI Automation). Barele de mesaje
  (`ErrorBar`, `InfoBar`) sunt elemente de text al căror nume este mesajul. Previzualizarea
  camerei are id-ul `CameraPreview`; dacă „curge” se vede comparând capturi succesive ale
  ferestrei.
- O sesiune locală poate primi refuz la: mutarea în alt folder de lucru și rularea
  `db\setup.ps1` pe `LicentaDb`. Crearea și ștergerea unei baze de probă cu alt nume au
  trecut.
- Verificarea interfeței cu fișiere: dialogurile Windows de alegere a folderului se
  completează prin UI Automation (câmpul cu id `1152`, butonul cu id `1`); tastele trimise cu
  `SendKeys` nu ajung în ele. Butoanele dialogurilor de confirmare din aplicație au id-urile
  `PrimaryButton` și `CloseButton`. Suprafața de desen are id-ul `Canvas`; pe ea se lucrează
  cu mouse real.
- O probă de interfață descoperă lucruri pe care testele view-model-urilor nu le pot vedea
  (legarea controalelor): după orice schimbare de pagină, pagina se pornește și se folosește.
- Pe Windows, testele de integrare rulează pe instanța LocalDB `LicentaTest`
  (`. .\tools\test-sql.ps1 start`). LocalDB nu știe criptare, de aceea infrastructura de teste
  acceptă pentru ea o conexiune necriptată; aplicația nu acceptă niciodată așa ceva.
- Verificarea interfeței: aplicația se pornește din `Licenta\bin\Debug\net10.0-windows`, cu un
  `appsettings.Local.json` pus acolo care arată spre o bază de probă creată cu
  `db\setup.ps1 -Database LicentaVerify`. `x:Name` din XAML este `AutomationId`. Câmpurile de
  parolă acceptă `ValuePattern.SetValue`, butoanele `Invoke`; elementele meniului lateral cer
  un clic real. Capturile se fac cu `PrintWindow`, ca să conțină doar fereastra aplicației.
- Un subagent pornit în worktree poate porni de la `master`, nu de la branch-ul pasului: i se
  cere întâi `git merge --ff-only <branch>`.
- În cloud, serviciul Docker pornit ca task de fundal este oprit după o limită de timp;
  `tools/test-sql.sh` îl pornește detașat și refolosește containerul oprit, cu datele lui.

## Întrebări deschise pentru utilizator

- Cele două conversații din claude.ai menționate de utilizator nu pot fi citite din sesiunea
  de cod; dacă au decizii importante, trebuie lipite aici.
- **Parolă de schimbat la primul login?** Acum, parola pusă de un Admin la crearea contului
  sau la resetare rămâne valabilă până o schimbă utilizatorul din Settings. Se poate adăuga
  obligația de a o schimba la prima autentificare (o coloană în `Users`, o migrare nouă și un
  ecran). Nu era în planul Pasului 2; de decis de utilizator.
- **Defecte foarte mici.** O poză mare este micșorată la 512×512; un defect de câțiva pixeli
  în original poate dispărea. Soluțiile din plan: zona de interes (există acum) sau împărțirea
  imaginii în bucăți (nu există). De hotărât de utilizator, pe pozele lui reale, înainte de
  Pasul 6: sunt defectele vizibile în copia de lucru din editorul Brush?
- **Trei observații mărunte de la proba cu camera reală** (ora UTC în numele pozei, „1 images”,
  editorul îngust cu panoul camerei deschis; vezi „Camera reală”, la Pasul 4): se repară?

## Ce urmează: Pasul 5

Specificația completă este în `docs/plan.md`, secțiunea „Pasul 5” (evaluarea datasetului). De
ținut cont din Pasul 4:

- Serverul ML are nevoie de căile fișierelor: ele se construiesc în aplicație cu
  `ProjectPaths` (din `StorageKey`, `FileKey`, `MaskKey`) și se trimit relative la rădăcina de
  date; `paths.py` le validează pe server. `IDataRootGuard.EnsureReady()` dă rădăcina în forma
  `\\?\C:\…`; înainte de a o da procesului Python trebuie verificat că acesta o acceptă.
- Lista imaginilor unui proiect, cu etichetă, parte, hash și amprentă: `IDatasetService.ListImagesAsync`.
- Pragurile de la Pasul 5 (minim 100 de poze OK, 30 pe tip de defect) au nevoie de numărul de
  imagini pe tip de defect; baza nu îl ține (măștile sunt pe disc). Se calculează din măști,
  pe server.
- Procedurile datasetului cer Admin. La Pasul 7, pagina Inspection (și Operatorul) va avea
  nevoie măcar de lista proiectelor: o migrare nouă.
- `OriginalName` este doar pentru afișare; fișierele de pe disc au nume din GUID-uri.
- Orice text nou intră în ambele fișiere de resurse; un text compus din bucăți se face cu o
  cheie de format (`Common_Sentences`), nu prin alipire în cod.
- O inspecție live care rulează mult timp fără tastatură și mouse ar bloca aplicația după
  `AutoLockMinutes`; la Pasul 7 trebuie decis dacă inspecția în curs contează ca activitate.
  Camera din pagina Dataset se închide acum la blocare.
