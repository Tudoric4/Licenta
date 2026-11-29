# memory.md — starea proiectului

Fișierul acesta spune unde am ajuns. Se actualizează la finalul fiecărui pas.
Ultima actualizare: 2026-11-29, la finalul Pasului 1.

## Unde suntem

**Pasul 1 este terminat în cod și verificat în mediul cloud. Verificarea pe Windows nu a fost
făcută încă** (vezi „De verificat pe Windows”). Urmează Pasul 2, care pornește când
utilizatorul spune „fă pasul 2” (protocolul este în skill-ul `pas`, specificația în
`docs/plan.md`).

| Pas | Conținut | Stare |
|---|---|---|
| 0 | Fundație: structură, reguli, plan, skill-uri, diagramă, review cod existent | gata |
| 1 | Bază de date nouă, autentificare, sesiuni, roluri Admin/Operator | gata, neverificat pe Windows |
| 2 | Scheletul interfeței: WPF-UI, MVVM, navigare pe roluri, limbă en/ro, pagina Users | neînceput |
| 3 | Serverul Python (FastAPI), pornit automat din aplicație, GPU, contractul API | neînceput |
| 4 | Proiecte, import poze OK, unealta Brush, dataset 512×512 | neînceput |
| 5 | Modulul de evaluare a datasetului | neînceput |
| 6 | Antrenarea inițială, model Champion v1 | neînceput |
| 7 | Inspecție din folder sau cameră live, verdict + overlay, istoric | neînceput |
| 8 | Feedback operator, coadă, prag N, Challenger vs. Champion, promovare | neînceput |
| 9 | Teste cap-coadă, ghid de instalare, documentație pentru licență | neînceput |

## De verificat pe Windows (Pasul 1)

Nimic din lista aceasta nu s-a putut rula în cloud. Se rulează din rădăcina repo-ului, pe
calculatorul utilizatorului, după `git pull` pe `master`. Rezultatul se notează aici.

1. Recrearea bazei de date. Șterge `LicentaDb` existentă (utilizatorul a autorizat asta pentru
   Pasul 1) și cere tastarea numelui bazei pentru confirmare:

   ```powershell
   powershell -ExecutionPolicy Bypass -File .\db\setup.ps1 -Reset
   ```

   Așteptat: „Applied 001_auth.sql”, „Schema version: 1”, „Users exist: no”.
   Scriptul a fost rulat doar cu PowerShell 7 pe Linux; pe Windows PowerShell 5.1 și cu
   autentificare Windows este prima rulare.
2. Build și teste (testele de integrare apar „skipped” pe Windows; e normal, vezi mai jos):

   ```powershell
   dotnet build Licenta.slnx
   ```

   ```powershell
   dotnet test Licenta.Tests/Licenta.Tests.csproj
   ```

3. Pornirea aplicației:

   ```powershell
   dotnet run --project Licenta
   ```

   De urmărit, în ordine:
   - apare fereastra „Create the first administrator”; un nume de 2 caractere și o parolă de
     9 caractere sunt refuzate cu mesajul potrivit;
   - după creare apare fereastra de login; login cu parola corectă deschide fereastra
     principală, care arată numele și rolul „Administrator”;
   - „Sign out” duce înapoi la login; închiderea ferestrei principale închide și procesul
     (verificat în Task Manager că nu rămâne `Licenta.exe`);
   - parolă greșită de 5 ori, apoi a 6-a încercare: mesaj cu timpul de așteptat (1 minut);
   - numele scris cu alte majuscule funcționează, iar fereastra arată numele așa cum a fost
     creat;
   - cursorul este în câmpul de utilizator la deschidere, iar Enter apasă butonul;
   - în timpul verificării parolei fereastra nu îngheață (bara de progres se mișcă).
4. Limba română: în `Licenta\bin\Debug\net10.0-windows\appsettings.Local.json` se pune
   `{ "Ui": { "Language": "ro" } }` și se repornește; toate textele trebuie să fie în română.
5. Logul din `%LOCALAPPDATA%\Licenta\logs` există și nu conține parole sau numele tastat la
   login-urile eșuate.
6. Cu SQL Server oprit, aplicația arată mesajul generic despre baza de date și se închide.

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
8. BCrypt pe firul de interfață — rulează pe fir de fundal (de confirmat vizual pe Windows).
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
  vrea să facă nimic manual în git.
- Codul trebuie să fie foarte bine optimizat și foarte sigur (regulile sunt în `CLAUDE.md`).
- Se lucrează cu subagenți; utilizatorul a cerut explicit confirmarea acestui lucru.
- Ținta de acuratețe este peste 99% dacă este posibil; nu se poate garanta dinainte.
- Modulul de evaluare a datasetului (Pasul 5) verifică numărul și calitatea pozelor și
  blochează antrenarea când datele sunt insuficiente.
- **Baza de date de pe calculatorul utilizatorului:** pe 2026-11-29 a autorizat ștergerea și
  recrearea `LicentaDb` (conținea doar tabela `Users`). Autorizarea acoperă doar Pasul 1.
  După ce baza conține date reale, nu se mai șterge fără o confirmare nouă.
- Calculatorul utilizatorului: Windows 11, RTX 4060 de laptop, SQL Server Express
  (`localhost\SQLEXPRESS`), repo-ul clonat local în folderul `Licenta`.

## Mediul de lucru

- Sesiunile cloud nu se pot conecta la calculatorul utilizatorului: folderul `Licenta` apare
  în lista de Remote Control, dar calculatorul nu îl oferă sesiunilor cloud (cauză
  nedeterminată). Verificările de pe Windows se fac într-o sesiune pornită direct pe acel
  calculator, în folderul repo-ului.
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
