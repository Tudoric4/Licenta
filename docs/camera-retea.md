# Camera de rețea (Pasul 9)

Contractul pasului: ce face aplicația cu o cameră IP, unde îi păstrează setările, ce verifică
și ce limite are. Specificația este în `docs/plan.md`, „Pasul 9 — Camera de rețea (RTSP)”.

Pe scurt: pe lângă camera locală (USB, după număr), aplicația poate citi o cameră IP prin
**RTSP**, la fel în pagina Dataset (poze pentru dataset) și în pagina Inspection (inspecție
live). Aplicația este doar **client**: deschide ea conexiunea spre cameră și nu ascultă pe
niciun port.

## Decizii

| Decizie | Motiv |
|---|---|
| O singură cameră de rețea **pe stație** (calculator + cont Windows), nu pe proiect; fără migrare | Camera ține de locul în care stă calculatorul, iar parola ei nu are ce căuta în baza de date |
| Setările stau în `station/network-camera.bin`, sub rădăcina de date, cu tot conținutul criptat cu DPAPI pentru contul Windows curent | Niciun secret în repo, în bază sau în log; rădăcina de date are deja drepturi doar pentru contul curent |
| Doar un **Admin** setează, schimbă sau șterge camera (pagina Settings); un Operator doar alege între „Local” și „Network” | Operatorul nu trimite aplicația spre o adresă aleasă de el |
| Se acceptă doar `rtsp://` și `rtsps://`; utilizatorul și parola se introduc în câmpuri separate, niciodată în adresă | OpenCV ar deschide cu același apel și fișiere sau alte protocoale; o parolă în adresă ar ajunge afișată în pagini |
| Parola păstrată se refolosește doar dacă schema, gazda, portul și utilizatorul rămân aceleași | O adresă schimbată nu primește parola altei camere |
| Fluxul se citește prin FFmpeg-ul livrat cu OpenCvSharp, prin TCP, cu limită de timp la deschidere (8 s) și la citirea unui cadru (5 s) | Fără pachet nou; un flux mort nu ține un fir blocat la nesfârșit |
| Un flux întrerupt este redeschis de cel mult 3 ori de la ultimul cadru primit, cu pauză de 2 s înaintea fiecărei încercări; apoi camera este închisă cu un mesaj. Cât durează reconectarea, un avertisment desenat peste imagine (nu o bară care mută pagina) spune că imaginea afișată este ultima primită, iar pagina Dataset nu mai lasă să fie luată o poză | O poză înghețată fără niciun mesaj ar putea fi luată drept imagine live |
| Cu o cameră de rețea setată, ea este alegerea implicită în pagini, până când utilizatorul alege altceva; o cameră setată din nou sau cu altă adresă redevine alegerea implicită | Adminul a setat-o ca să fie folosită |

## Adresa

`NetworkCameraAddress.TryParse` (`Licenta.Core/Camera/NetworkCameraAddress.cs`) acceptă o
adresă doar dacă:

- schema este `rtsp` sau `rtsps` (orice altceva — `http`, `file`, `udp`, o cale de fișier, un
  număr — este refuzat înainte de a ajunge la OpenCV);
- are o gazdă (nume, IPv4 sau IPv6 între paranteze drepte) și, opțional, un port între 1 și
  65535 (implicit 554 pentru `rtsp`, 322 pentru `rtsps`);
- **nu** conține utilizator sau parolă (`utilizator:parolă@`), fragment (`#…`), spații,
  caractere de control, caractere invizibile (de formatare, de exemplu spațiul de lățime zero)
  sau `\ " < > ^ ` { | }`;
- gazda nu conține `%` (caractere codate sau zona unei adrese IPv6 locale), iar calea nu are
  segmente `.` sau `..`, nici codate (`%2e`): ar fi rezolvate, deci camerei i s-ar cere altă
  cale decât cea afișată;
- are cel mult 512 caractere.

Forma păstrată și afișată este cea canonică, `schemă://gazdă:port/cale?interogare`, cu gazda
scrisă cu litere mici. Ea nu conține niciodată utilizatorul sau parola.

Utilizatorul (cel mult 64 de caractere, fără spații) și parola (cel mult 128, fără caractere de
control) sunt opționale; o parolă fără utilizator este refuzată. Adresa de conectare, cu ele
incluse, este construită într-un singur loc (`ToConnectionAddress`), cu fiecare parte trecută
prin `Uri.EscapeDataString`, deci un `@`, `:` sau `/` dintr-o parolă nu poate schimba gazda.
Adresa de conectare ajunge doar la OpenCV; nu este păstrată, afișată sau scrisă în log.

## Fișierul de pe disc

| Cale (sub rădăcina de date) | Conținut |
|---|---|
| `station/network-camera.bin` | JSON `{ "v": 1, "address", "user", "password" }`, criptat în întregime cu DPAPI (`DataProtectionScope.CurrentUser`, cu o entropie proprie aplicației). Cel mult 16 KiB |

- Fișierul este scris și citit prin `IProjectStore`, deci cu aceleași verificări de cale și de
  mărime ca orice alt fișier al aplicației.
- La citire, tot ce nu este exact ce a scris aplicația înseamnă „nicio cameră setată”: fișier
  prea mare, care nu poate fi decriptat (alt cont Windows, alt calculator, fișier modificat),
  JSON cu altă versiune, adresă care nu mai trece validarea, parolă fără utilizator.
- Octeții în clar sunt șterși din memorie imediat după criptare sau decriptare. Parola devine
  șir în memorie doar la deschiderea camerei și la o salvare care o păstrează; citirea pentru
  pagini (`GetInfoAsync`, la fiecare vizită) află doar **dacă** există o parolă, fără să o
  scoată din document.
- Pagina Settings nu primește niciodată parola înapoi (`NetworkCameraInfo.HasPassword`). Caseta
  de parolă este golită după fiecare salvare. O casetă goală păstrează parola salvată; pentru a
  salva camera **fără** parolă se bifează „Remove the saved password”.
- La salvare, fișierul vechi este șters înaintea scrierii celui nou (depozitul de fișiere scrie
  doar nume libere). O anulare este luată în seamă doar înainte de ștergere; un disc care refuză
  scrierea lasă stația fără cameră setată, iar pagina o spune.

## Cine ce poate

| Acțiune | Admin | Operator |
|---|---|---|
| Vede cardul „Network camera” din Settings | da | nu |
| Salvează, testează, șterge camera | da | nu (depozitul răspunde `NotAuthorized`) |
| Alege „Local” sau „Network” în Dataset și Inspection | da | da |
| Vede adresa camerei (fără utilizator și parolă) | da | da |

Înainte de o salvare sau de o ștergere, pagina Settings verifică sesiunea în baza de date
(`ISessionGuard.VerifySessionAsync`): un cont dezactivat, cu rolul schimbat sau cu sesiunea
revocată între timp este deconectat acolo, iar depozitul refuză apoi.

**Limită:** refuzul însuși este în aplicație (`NetworkCameraStore`, pe baza sesiunii curente),
nu într-o procedură stocată, pentru că fișierul aparține contului Windows, nu bazei. Cine are
acces la contul Windows poate șterge fișierul, la fel ca pe `appsettings.Local.json`; nu îl
poate însă citi din alt cont și nu poate afla parola din el fără a rula cod sub același cont.

## Deschiderea și citirea

`Licenta/Services/OpenCvCameraService.cs`:

- `OpenAsync(CameraSource)` răspunde cu o stare: `Opened`, `NotFound` (cameră locală),
  `NotConfigured` (nicio cameră de rețea setată) sau `Unreachable` (camera de rețea nu a
  răspuns, a refuzat autentificarea sau nu trimite un flux video). Deschiderea rulează pe un fir
  de fundal și poate fi anulată: apelul se întoarce imediat, iar o conexiune care se deschide
  totuși mai târziu este închisă.
- Fiecare cadru este acceptat doar dacă are 8 biți pe canal, 1, 3 sau 4 canale și o mărime pe
  care ar avea-o voie o poză importată (`DatasetRules.IsValidImageSize`). O cameră care trimite
  doar cadre nefolosibile este închisă. Verificarea se face după decodare: ține cadrele
  nepotrivite departe de restul aplicației, nu limitează memoria folosită de FFmpeg.
- `ICameraSession.Lost` se încheie când camera s-a oprit singură (scoasă din priză, flux care nu
  a mai putut fi redeschis). Paginile închid atunci camera și afișează un mesaj; o inspecție
  live se oprește. Regula se aplică acum și camerei locale, care înainte lăsa o poză înghețată.
- `ICameraSession.IsReconnecting` este adevărat cât fluxul este întrerupt și se încearcă
  redeschiderea; paginile afișează un avertisment, inspecția nu calculează nimic pe cadrul
  vechi (un verdict nou apare doar la un cadru nou), iar pagina Dataset nu lasă să fie luată o
  poză.
- Bugetul de 3 redeschideri se numără de la ultimul cadru primit: un flux redeschis care se
  rupe din nou înainte să dea un cadru nu primește încercări în plus. Un flux care dă măcar un
  cadru între două întreruperi este redeschis de fiecare dată (o rețea cu întreruperi scurte nu
  oprește inspecția), cu avertismentul afișat de fiecare dată.
- Plecarea din pagina Dataset în timp ce camera încă se deschide anulează deschiderea; camera nu
  rămâne pornită în spatele altei pagini.
- Un flux FFmpeg nu este atins niciodată din alt fir decât cel care citește: la închidere,
  firul este așteptat cel mult 3 s, iar dacă o citire este încă blocată, resursele sunt
  eliberate când ea se întoarce (cel mult limita de 5 s).

Cât durează: deschiderea unei camere care nu răspunde, 8 s; anunțarea unei camere căzute
definitiv, aproximativ 30 s (trei încercări a câte 2 s pauză + 8 s limită; cel mult 45 s dacă
fiecare redeschidere reușește în ultima clipă și apoi nu vine niciun cadru); închiderea camerei
în timpul unei citiri blocate, 3 s. Fereastra rămâne utilizabilă în tot acest timp. Limita de
8 s nu acoperă căutarea numelui în DNS, pe care FFmpeg nu o poate întrerupe: cu un nume de
gazdă și un DNS care nu răspunde, deschiderea poate dura mai mult (anularea rămâne imediată).

## Mesaje și log

Utilizatorul vede doar mesaje generice („camera de rețea nu a putut fi contactată…”). În log
ajung: faptul că o cameră a fost salvată sau ștearsă (fără adresă; doar dacă are utilizator și
parolă), refuzurile, o deschidere eșuată (fără motiv: FFmpeg nu spune lui OpenCV dacă parola a
fost greșită, dacă nu a răspuns nimeni sau dacă nu a venit un flux video), numele tipului de
excepție la o citire eșuată, reconectările și pierderea camerei. **Nu** ajung în log adresa, utilizatorul, parola și nici mesajele de eroare ale
bibliotecii video, care pot conține adresa de conectare.

## Limite acceptate

- **RTSP simplu nu este criptat**: nici imaginea, nici autentificarea (Basic trimite parola
  aproape în clar; Digest nu trimite parola, dar imaginea rămâne în clar). Camera trebuie să
  stea pe rețeaua izolată a liniei. `rtsps://` este acceptat, dar **nu a fost probat**, iar
  FFmpeg nu verifică în mod implicit certificatul camerei.
- Camera este un dispozitiv de încredere în privința protocolului: decodarea fluxului se face în
  FFmpeg, a cărui versiune este fixată o dată cu pachetul OpenCvSharp. O cameră poate răspunde
  cu o redirecționare spre altă adresă RTSP, pe care FFmpeg o urmează cu aceleași date de
  autentificare; regula „parola merge doar la gazda pentru care a fost dată” ține deci doar cât
  camera însăși este de încredere.
- Transportul TCP este cerut de OpenCV cât timp variabila de mediu
  `OPENCV_FFMPEG_CAPTURE_OPTIONS` nu este setată pentru procesul aplicației; aplicația nu o
  setează și nu o poate anula.
- O singură cameră de rețea pe stație; pentru alta, Adminul o înlocuiește în Settings.
- Fișierul este legat de contul Windows și de calculator: pe alt calculator sau în alt cont,
  camera trebuie setată din nou.
- Parola camerei există în memoria aplicației ca șir cât durează deschiderea; .NET nu poate
  garanta ștergerea unui șir.
- Probat doar cu fluxul generat de `tools/rtsp-test/server.py` (Motion JPEG, 640×480, TCP,
  autentificare Basic). **Neprobat cu o cameră IP reală** (H.264/H.265, Digest, rezoluții mari).

## Cum se probează fără o cameră IP

`tools/rtsp-test/` (detalii în `tools/rtsp-test/README.md`):

- `server.py` — un server RTSP minim, doar pe `127.0.0.1`, cu opțiuni pentru parolă, pentru
  închiderea conexiunii și pentru un flux care tace;
- `probe/` — un program care conduce serviciul real de cameră al aplicației pe acest server și
  verifică deschiderea, parola, limitele de timp, reconectarea, pierderea camerei, că niște
  cuvinte ca `udp` din interogare nu schimbă transportul și că în log nu ajunge nimic secret.
  Nu face parte din `dotnet test`: se rulează de mână după orice schimbare în
  `OpenCvCameraService`.

```powershell
dotnet run --project .\tools\rtsp-test\probe -- (Resolve-Path .\ml\.venv\Scripts\python.exe).Path (Resolve-Path .\tools\rtsp-test\server.py).Path
```

Cu o cameră reală sau cu un telefon care are o aplicație de tip „IP camera”: adresa RTSP a
dispozitivului se introduce în Settings → Network camera, apoi „Test connection”.
