# memory.md — starea proiectului

Fișierul acesta spune unde am ajuns. Se actualizează la finalul fiecărui pas.
Ultima actualizare: 2026-11-29, după verificarea Pasului 1 pe Windows.

## Unde suntem

**Pasul 1 este terminat în cod, verificat în mediul cloud și verificat pe Windows.** Bug-ul de
limbă găsit la verificare a fost reparat și reverificat, iar `LicentaDb` a fost recreată din
scripturi (schema 1, fără conturi). La prima pornire utilizatorul își creează primul
administrator. Urmează Pasul 2, care pornește când
utilizatorul spune „fă pasul 2” (protocolul este în skill-ul `pas`, specificația în
`docs/plan.md`).

| Pas | Conținut | Stare |
|---|---|---|
| 0 | Fundație: structură, reguli, plan, skill-uri, diagramă, review cod existent | gata |
| 1 | Bază de date nouă, autentificare, sesiuni, roluri Admin/Operator | gata; verificat pe Windows |
| 2 | Scheletul interfeței: WPF-UI, MVVM, navigare pe roluri, limbă en/ro, pagina Users | în lucru (branch `pas-2-schelet-interfata`) |
| 3 | Serverul Python (FastAPI), pornit automat din aplicație, GPU, contractul API | neînceput |
| 4 | Proiecte, import poze OK, unealta Brush, dataset 512×512 | neînceput |
| 5 | Modulul de evaluare a datasetului | neînceput |
| 6 | Antrenarea inițială, model Champion v1 | neînceput |
| 7 | Inspecție din folder sau cameră live, verdict + overlay, istoric | neînceput |
| 8 | Feedback operator, coadă, prag N, Challenger vs. Champion, promovare | neînceput |
| 9 | Teste cap-coadă, ghid de instalare, documentație pentru licență | neînceput |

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

### Rămas deschis

1. **Primul administrator al bazei reale nu este creat.** `LicentaDb` a fost recreată pe
   2026-11-29, la cererea repetată a utilizatorului (prima încercare fusese blocată de
   verificarea de siguranță a sesiunii locale). Are schema 1, 7 tabele, 8 proceduri în `app` și
   niciun cont. Cu configurarea implicită aplicația deschide „Create the first administrator”;
   contul îl creează utilizatorul, cu parola lui. **De acum baza este cea reală: nu se mai
   șterge fără o confirmare nouă.**
2. Căsuțele de mesaj (`MessageBox`) au aspectul clasic de Windows, fără stiluri vizuale. Doar
   estetic; dispare la Pasul 2, odată cu WPF-UI.

De ce testele de integrare nu rulează pe Windows fără pregătire: ele creează un cont SQL cu
parolă, iar SQL Server Express acceptă implicit doar autentificare Windows. În cloud rulează
pe un SQL Server Express în container.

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

- Cine repetă încercările poate ține un cont în pauză; deblocarea o face administratorul bazei
  (`db/tools/unlock-user.sql`), iar din aplicație vine la Pasul 2.
- Dovada parolei ține loc de parolă până la schimbarea ei, deci nu trebuie să ajungă nicăieri.
- Un cont Windows administrator al SQL Server poate face orice; pe calculatorul de
  dezvoltare acesta este contul utilizatorului.
- Sesiunea expiră pe server după 60 de minute fără activitate, dar interfața află abia la
  următorul apel. Blocarea la inactivitate vine la Pasul 2.
- Schimbarea parolei există în servicii (`ChangeOwnPasswordAsync`), dar nu are încă fereastră.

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
| Fiecare produs / linie este un „proiect” separat | Aplicația trebuie să fie generală |
| Engleză implicit, română din setări | Cerința utilizatorului |
| Modele mici, antrenate pe rând, precizie mixtă | GPU țintă: RTX 4060 de laptop |
| Set fix de test izolat și meta-model pe predicții out-of-fold | Altfel acuratețea măsurată iese fals de mare |
| Un branch per pas, apoi `master` adus la zi și push, fără a întreba | Utilizatorul vrea ca rezultatul să apară direct în repo |
| Cod și comentarii noi în engleză | Decizia sesiunii, se poate schimba la cerere |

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
- În cloud, serviciul Docker pornit ca task de fundal este oprit după o limită de timp;
  `tools/test-sql.sh` îl pornește detașat și refolosește containerul oprit, cu datele lui.

## Întrebări deschise pentru utilizator

- Cele două conversații din claude.ai menționate de utilizator nu pot fi citite din sesiunea
  de cod; dacă au decizii importante, trebuie lipite aici.

## Ce urmează: Pasul 2

Specificația completă este în `docs/plan.md`, secțiunea „Pasul 2”. De ținut cont din Pasul 1:

- Ferestrele actuale (`LoginWindow`, `FirstAdminWindow`, `MainWindow`) sunt scrise fără
  framework MVVM și se refac în stilul nou; logica din ele se mută în view-model-uri din
  `Licenta.Core`.
- Pagina Users are nevoie de proceduri noi (listă, dezactivare, resetare parolă, deblocare),
  deci de o migrare `002`. Deblocarea din aplicație închide limita „cont ținut în pauză”
  pentru toți în afară de ultimul Admin.
- Schimbarea parolei proprii are deja serviciul; îi trebuie doar fereastra.
- Blocarea la inactivitate trebuie să țină cont că sesiunea expiră pe server după 60 de minute.
- Schimbarea limbii fără repornire: `Texts` citește acum cultura curentă la fiecare apel, dar
  `{loc:Loc}` se evaluează o singură dată, la încărcarea ferestrei.
