# Licenta — aplicație de inspecție vizuală industrială

Proiect de licență: aplicație desktop generală (orice produs / linie / fabrică) în care
utilizatorul își construiește propriul dataset din poze sau dintr-o cameră live, antrenează
un ansamblu de modele și inspectează produse, cu re-antrenare automată din feedback.

- Interfața este **obligatoriu .NET** (WPF, .NET 10). Partea de ML rulează într-un server
  Python local, pornit de aplicație.
- Fluxul complet este în `docs/flux-aplicatie.md`.

## Înainte de orice task

1. Citește `memory.md` — spune exact la ce pas suntem, ce e gata și ce urmează.
2. Pentru „unde e X” sau „ce fișier schimb pentru Y” folosește skill-ul `harta-proiect`
   (`.claude/skills/harta-proiect/SKILL.md`), nu recitit tot codul.
3. Când utilizatorul spune „fă pasul N” (sau `/pas N`), urmează skill-ul `pas`
   (`.claude/skills/pas/SKILL.md`). Specificația fiecărui pas este în `docs/plan.md`.

## Cum lucrăm

- Se lucrează **pe pași**, în ordinea din `memory.md`. Cererea „fă pasul N” este acordul
  pentru pasul N și doar pentru el; nu începe pasul următor fără o cerere nouă.
- Un branch per pas: `pas-N-nume-scurt`.
- La finalul fiecărui pas, în această ordine: build, teste, review independent al codului
  nou, actualizare `memory.md` și skill `harta-proiect`, commit, aducerea branch-ului în
  `master` (fast-forward sau merge obișnuit), push pentru ambele, aducerea bazei reale la zi
  (mai jos), raport către utilizator.
- **Baza reală `LicentaDb` se aduce la zi de către sesiune după fiecare pas care adaugă o
  migrare**, fără a mai întreba (cerut de utilizator pe 2026-12-05): într-o sesiune pe
  calculatorul utilizatorului, după ce pasul este verificat și împins, se face o copie de
  siguranță `COPY_ONLY` și se rulează `.\db\setup.ps1` **fără `-Reset`**, apoi se verifică
  versiunea schemei și că datele sunt neschimbate. Acordul acoperă doar aplicarea migrărilor:
  `-Reset`, ștergerea sau modificarea datelor din `LicentaDb` cer în continuare o confirmare
  nouă, iar probele din aplicație rămân pe o bază de probă. În mediul cloud nu se poate; se
  notează în `memory.md` că utilizatorul are de rulat comanda.
- **Commit și push se fac fără a mai întreba.** Utilizatorul a cerut explicit ca rezultatul
  fiecărei etape să apară direct în repo, fără ca el să facă merge. Fără pull request dacă nu
  e cerut. Nu se forțează niciodată un push și nu se rescrie istoria lui `master`.
- Conversația cu utilizatorul este în română.
- Cod, identificatori și comentarii noi: engleză. Textele din interfață stau doar în fișiere
  de resurse (engleză implicit, română selectabilă din setări), niciodată scrise direct în cod.

## Reguli de calitate

Cerință explicită a utilizatorului: cod foarte bine optimizat și foarte sigur, fără
vulnerabilități. Se aplică la orice modificare.

Securitate:
- SQL doar parametrizat. Niciun string concatenat în interogări.
- Niciun secret, parolă sau connection string cu credențiale în repo. Configurarea stă în
  fișiere de configurare; valorile locale sunt ignorate de git.
- Parolele trec prin BCrypt pe client; baza de date păstrează doar saltul și SHA-256 al
  rezultatului și face ea verificarea (`docs/auth.md`). Nu se loghează parole, hash-uri,
  token-uri și nici numele tastat la un login eșuat.
- **Baza de date nu are încredere în client.** Orice operație cu drepturi se verifică în
  procedura stocată, pe baza token-ului de sesiune; rolul nu se primește niciodată de la
  client. Verificarea din servicii și ascunderea butoanelor sunt doar pentru răspuns rapid.
- Într-o procedură stocată, un parametru secret (dovada parolei, token) se transformă în hash
  într-o variabilă locală în primele instrucțiuni și nu apare în nicio interogare și în niciun
  apel de funcție: SQL Server reține valorile parametrilor în planurile de execuție.
- Tabelele care pot fi scrise de apeluri neautentificate trebuie să aibă creșterea limitată
  (curățenie, fără rânduri pentru apeluri neatribuibile).
- Serverul Python ascultă doar pe `127.0.0.1` și acceptă doar cereri cu token-ul generat de
  aplicație la pornire.
- Orice cale de fișier și orice imagine primită se validează (fără ieșire din folderul
  proiectului, limită de dimensiune, format verificat).
- Ponderile modelelor se încarcă doar în format sigur (`safetensors` sau
  `torch.load(..., weights_only=True)`); niciodată pickle din surse neverificate.
- Mesajele de eroare afișate utilizatorului sunt generice; detaliile merg doar în log.
- Versiunile dependențelor sunt fixate și verificate de vulnerabilități la fiecare pas.

Performanță și stabilitate:
- Nimic lent pe firul de interfață: I/O, SQL, hashing, procesare de imagini și apelurile
  către serverul ML sunt asincrone sau pe fir de fundal.
- Resursele se eliberează explicit (conexiuni, imagini, memorie GPU).
- Pe GPU-ul țintă (RTX 4060 de laptop) modelele se antrenează pe rând, cu precizie mixtă.
- Fiecare operație de durată poate fi anulată și raportează progres.

Corectitudinea măsurătorilor:
- Setul fix de test nu intră niciodată în antrenare, nici prin feedback-ul operatorului.
- Meta-modelul se antrenează doar pe predicții out-of-fold.
- Nu se raportează o acuratețe care nu a fost măsurată pe setul de test.

## Comenzi

Recrearea bazei de date pe Windows (șterge toate datele; cere confirmare tastată):

```powershell
.\db\setup.ps1 -Reset
```

Build, teste și verificarea pachetelor, la fel pe Windows și în mediul cloud Linux:

```bash
dotnet build Licenta.slnx
```

```bash
dotnet test Licenta.Tests/Licenta.Tests.csproj
```

```bash
dotnet list Licenta.Core/Licenta.Core.csproj package --vulnerable --include-transitive
```

Testele de integrare rulează doar când variabila `LICENTA_TEST_SQL` este setată (vezi mai
jos); altfel apar ca „skipped”. Un pas care atinge baza de date nu este verificat până când
ele nu au rulat efectiv.

SQL Server Express de test, în container (pornește și Docker dacă e oprit):

```bash
tools/test-sql.sh start
```

```bash
eval "$(tools/test-sql.sh env)"
```

Pe Windows, fără Docker: o instanță LocalDB separată de baza aplicației (același motor ca SQL
Server Express). Comanda setează și `LICENTA_TEST_SQL` în fereastra curentă de PowerShell:

```powershell
. .\tools\test-sql.ps1 start
```

Mediul Python al serverului ML pe Windows (`ml\.venv`; cu `-SkipTorch` fără PyTorch, rapid):

```powershell
.\ml\setup.ps1
```

Testele Python, din folderul `ml` (pe Linux: `.venv/bin/python`; instalarea este în `ml/README.md`):

```bash
.venv/Scripts/python -I -m pytest
```

Testele C# care pornesc serverul Python real rulează doar când `LICENTA_TEST_ML` conține calea
folderului `ml` cu mediul instalat; altfel apar ca „skipped”. Un pas care atinge serverul ML
sau `Licenta.Core/Ml` nu este verificat până când ele nu au rulat efectiv:

```powershell
$env:LICENTA_TEST_ML = (Resolve-Path .\ml).Path
```

Verificarea unei diagrame Mermaid (o singură dată înainte: `npm ci` în `tools/check-mermaid`):

```bash
node tools/check-mermaid/check.js docs/flux-aplicatie.md
```

## Ce se poate verifica în mediul cloud

Linux, fără GPU și fără Windows.

- Se poate: compila partea .NET, rula testele din `Licenta.Tests`, rula scripturile SQL și
  testele de integrare pe SQL Server Express real (în container), rula testele Python pe CPU
  cu date mici, randa diagramele Mermaid.
- Nu se poate: porni interfața WPF, folosi autentificarea Windows la SQL Server, antrena
  modelele reale, folosi camera.

Ce nu se poate verifica aici se verifică pe calculatorul utilizatorului și se notează în
`memory.md`. Nu se declară verificat ceva ce a fost doar compilat.

Într-o sesiune pornită direct pe calculatorul utilizatorului (Windows) se pot verifica toate
cele de mai sus în afară de container: testele de integrare rulează pe LocalDB, iar interfața
se pornește și se conduce prin UI Automation, pe o bază de probă, niciodată pe `LicentaDb`.

Dacă .NET SDK lipsește din container: `apt-get update && apt-get install -y dotnet-sdk-10.0`.
