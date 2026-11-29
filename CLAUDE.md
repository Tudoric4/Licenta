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

## Cum lucrăm

- Se lucrează **pe pași**, în ordinea din `memory.md`. Nu începe pasul următor fără acordul
  explicit al utilizatorului.
- Un branch per pas: `pas-N-nume-scurt`. Fără pull request dacă nu e cerut.
- La finalul fiecărui pas, în această ordine: build, teste, review independent al codului
  nou, actualizare `memory.md` și skill `harta-proiect`, commit, push, raport către utilizator
  cu ce are de rulat el pe Windows.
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
- Parolele se stochează doar ca hash BCrypt. Nu se loghează parole, hash-uri sau token-uri.
- Rolurile (Admin / Operator) se verifică în servicii, nu doar prin ascunderea butoanelor.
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

Pe Windows (mediul real al aplicației):

```bash
dotnet build Licenta.slnx
```

În mediul cloud Linux (doar compilare, aplicația nu poate fi pornită aici):

```bash
EnableWindowsTargeting=true dotnet build Licenta.slnx
```

```bash
EnableWindowsTargeting=true dotnet list Licenta/Licenta.csproj package --vulnerable --include-transitive
```

## Limitele mediului cloud

Linux, fără GPU, fără Windows, fără SQL Server. Aici se poate: compila partea .NET, rula
testele Python pe CPU cu date mici. Nu se poate: porni interfața, rula SQL Server, antrena
modelele reale. Acestea se verifică de către utilizator pe Windows, iar rezultatul se notează
în `memory.md`. Nu se declară verificat ceva ce a fost doar compilat.
