# memory.md — starea proiectului

Fișierul acesta spune unde am ajuns. Se actualizează la finalul fiecărui pas.
Ultima actualizare: 2026-11-30, la închiderea Pasului 2.

## Unde suntem

**Pașii 0, 1 și 2 sunt terminați.** Aplicația are acum fereastra principală cu meniu lateral,
navigare pe roluri, pagina Users, setări cu limbă și temă, blocare la inactivitate. Paginile
Projects, Dataset, Training, Inspection și History există, dar sunt goale: le umple fiecare
pas următor. Urmează Pasul 3, care pornește când utilizatorul spune „fă pasul 3” (protocolul
este în skill-ul `pas`, specificația în `docs/plan.md`).

| Pas | Conținut | Stare |
|---|---|---|
| 0 | Fundație: structură, reguli, plan, skill-uri, diagramă, review cod existent | gata |
| 1 | Bază de date nouă, autentificare, sesiuni, roluri Admin/Operator | gata; verificat pe Windows |
| 2 | Scheletul interfeței: WPF-UI, MVVM, navigare pe roluri, limbă en/ro, pagina Users | gata; verificat pe Windows |
| 3 | Serverul Python (FastAPI), pornit la cerere și oprit după inactivitate, GPU, contractul API | în lucru (branch `pas-3-server-python`) |
| 4 | Proiecte, import poze OK, unealta Brush, dataset 512×512 | neînceput |
| 5 | Modulul de evaluare a datasetului | neînceput |
| 6 | Antrenarea inițială, model Champion v1 | neînceput |
| 7 | Inspecție din folder sau cameră live, verdict + overlay, istoric | neînceput |
| 8 | Feedback operator, coadă, prag N, Challenger vs. Champion, promovare | neînceput |
| 9 | Teste cap-coadă, ghid de instalare, documentație pentru licență | neînceput |

## Pasul 3 — în lucru: unde am rămas (2026-11-30)

Branch `pas-3-server-python`, împins pe GitHub, **neadus în `master`**. Sesiunea s-a oprit la
limita de utilizare, după review-ul independent și după reparațiile lui din cod.

Făcut și verificat pe Windows:

- `docs/api.md` (contractul), serverul Python `ml/licenta_ml/server` (token, antet `Host`,
  limită de corp, `/health`, `/gpu` prin NVML, `/shutdown`, joburi, `environment_check`),
  `ml/setup.ps1` rulat complet (PyTorch 2.15.0+cu132, `cuda available: True`).
- `Licenta.Core/Ml` (`MlServerHost`, `ProcessMlServerLauncher`, `MlHttpChannel`, `MlClient`),
  Dashboard cu „Verifică mediul ML”, pornire din timp pe Training și Inspection.
- Teste: C# 1024 trec, 53 sărite (doar cele SQL, pentru că `LICENTA_TEST_SQL` nu era setat),
  inclusiv 4 care pornesc serverul Python real (`LICENTA_TEST_ML`); Python 212 trec, 5 sărite
  (4 de legături simbolice, fără drept pe acest cont; una care cere lipsa PyTorch).
- Aplicația pornită pe baza de probă `LicentaVerify`: fără proces Python după login; verificarea
  arată RTX 4060 și PyTorch; după un minut de inactivitate procesul dispare și VRAM-ul revine;
  închiderea forțată și cea normală nu lasă procese; cădere cu și fără „motiv”; anulare; română;
  mesajul pentru mediu neinstalat.
- Măsurat: pornire la cald 0,6–0,7 s (la rece, după repornirea calculatorului: nemăsurat);
  doar serverul circa 47–84 MB RAM, 0 VRAM; cu PyTorch încărcat circa 550 MB RAM, 0 VRAM; cu
  context CUDA circa 680–780 MB RAM și circa 100 MiB VRAM.
- Review independent: nimic critic. Reparat: conexiunile fără cerere completă sunt închise după
  5 s și orice cerere refuzată își pierde conexiunea; un job care nu mai poate fi urmărit este
  anulat; liniile de log venite de la server sunt limitate; testul Python instabil.

**Rămas de făcut pentru închiderea pasului:**

1. `docs/api.md`: secțiune „Limite cunoscute” (un alt utilizator local poate ține serverul
   ocupat deschizând mereu conexiuni noi; clientul nu autentifică serverul), erorile `400` /
   `503` text simplu date de uvicorn înaintea filtrului, exemplele cu `cu132` / `13.2`,
   precizarea că lansatorul mediului virtual păstrează token-ul în mediul lui.
2. `docs/plan.md`, Pasul 4: rădăcina de date din `%ProgramData%` poate fi creată și scrisă de
   orice cont Windows; trebuie creată cu drepturi restrânse și verificat proprietarul
   (constatare medie a review-ului, de rezolvat înainte de primul fișier scris acolo).
3. `ml/setup.ps1`: actualizarea `pip` nu este verificată prin hash (singura descărcare așa).
4. Rulat toată suita și cu `LICENTA_TEST_SQL` (LocalDB), apoi din nou testele Python.
5. Restul acestui fișier (decizii, „Ce urmează: Pasul 4”), apoi `master` adus la zi și push.
6. Curățenie: baza de probă `LicentaVerify` de pe `localhost\SQLEXPRESS`, fișierul
   `Licenta\bin\Debug\net10.0-windows\appsettings.Local.json` (arată spre un folder gol),
   worktree-urile din `.claude/worktrees` și branch-urile locale `worktree-agent-*`.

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
- Într-o sesiune locală pe Windows, ștergerea unei baze de date și push-ul pot fi blocate de
  verificarea de siguranță a sesiunii până când utilizatorul le cere explicit în conversație;
  după cererea lui au trecut amândouă. Verificările de interfață se pot automatiza cu UI
  Automation.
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

## Ce urmează: Pasul 3

Specificația completă este în `docs/plan.md`, secțiunea „Pasul 3”. Pe 2026-11-30, înainte de
începerea pasului, utilizatorul a ales ca serverul să pornească la cerere, nu odată cu
aplicația; specificația a fost rescrisă în acest sens. De ținut cont din Pasul 2:

- Serviciile se înregistrează în `App.BuildHost`; hostul este pornit în `StartAsync` și oprit
  în `OnExit`, deci `MlServerHost` poate fi un serviciu găzduit (`IHostedService`).
- Starea serverului și a GPU-ului se afișează în Dashboard: `DashboardViewModel` și
  `Views/DashboardPage.xaml` au acum doar mesajul de bun venit și un text provizoriu
  (`Dashboard_Status`).
- Orice text nou intră în ambele fișiere de resurse; testele din `Ui/ResourceFilesTests.cs`
  pică altfel.
- O inspecție live care rulează mult timp fără tastatură și mouse ar bloca aplicația după
  `AutoLockMinutes`; la Pasul 7 trebuie decis dacă inspecția în curs contează ca activitate.
