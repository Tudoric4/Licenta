# memory.md — starea proiectului

Fișierul acesta spune unde am ajuns. Se actualizează la finalul fiecărui pas.
Ultima actualizare: 2026-12-14: scoaterea blocării automate la inactivitate; înainte, **ajustări de login și de pagini** (orice parolă, login păstrat pe calculator, Sign out și ML Environment în Settings, pagina Home cu proiectele, proiectul ales păstrat, camera fără model în Inspection; schema 12) și repararea ferestrei de login goale după Sign out. Înainte, în aceeași zi: **Pasul 9b, mai multe camere** (camere de rețea cu nume, pagina
Cameras, camerele locale după nume), cerut după proba camerei cu un telefon. Înainte, în aceeași
zi: **Pasul 9, camera de rețea (RTSP)**, cerut de utilizator ca prim pas din „integrarea IoT”. În aceeași zi, înainte: a doua antrenare reală pe MetalParts (făcută de utilizator) și
datele adunate pentru analiza ei, în `docs/analize/`. Înainte: 2026-12-13: pragul automat, repetarea înregistrării unei antrenări,
retragerea unui feedback, reparația SegFormer și mărunțișurile de după prima antrenare reală
(schema 11, serverul ML 0.10.0). Înainte: 2026-12-12, harta comună și tabelul pragului (0.9.0).

## Unde suntem

**Pașii 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 și 9b sunt terminați.** Pasul 9 este unul nou, adăugat pe
2026-12-14 la cererea utilizatorului: pe lângă camera locală, aplicația poate citi o **cameră IP
prin RTSP**, păstrată criptat pe stație (vezi „Ce s-a făcut la Pasul 9”). Pasul 9b (aceeași zi):
**până la 16 camere de rețea cu nume**, administrate de un Admin în pagina nouă **Cameras**
(file Network și Local); în Dataset și Inspection se alege felul, apoi camera dintr-o listă
(vezi „Ce s-a făcut la Pasul 9b”). Vechiul Pas 9 (teste cap-coadă, ghid de instalare, documentație) a devenit **Pasul
10** și pornește când utilizatorul spune „fă pasul 10”. Publicarea rezultatelor prin MQTT și un
server web propriu (broker + pagină) au fost doar discutate; nu sunt în plan și nu se încep
fără o cerere nouă.

Înainte de Pasul 9: aplicația învață din feedback: în
pagina Inspection, pe orice rezultat înregistrat, un Operator sau un Admin confirmă OK sau NOK
(la NOK poate corecta harta cu un Brush rapid), iar poza confirmată intră în dataset, mereu în
partea de antrenare. Când numărul de poze confirmate atinge pragul proiectului (implicit 50),
aplicația pornește singură o re-antrenare: antrenează un Challenger, măsoară din nou Champion-ul
pe același set fix de test și îl înlocuiește doar dacă modelul nou nu ratează mai multe defecte
și clasifică corect mai multe poze de test.

Înainte de Pasul 8: aplicația inspectează produse cu
modelul Champion al unui proiect: din pagina Inspection, un Operator sau un Admin alege
proiectul și sursa (un folder cu poze sau camera live) și primește pentru fiecare poză verdictul
OK / DEFECT, tipul defectului, scorurile, timpul și harta de defecte desenată peste poză; fiecare
inspecție înregistrată apare în pagina History, cu filtre, detaliu și export CSV.

Înainte de Pasul 7: aplicația antrenează modelele unui
proiect: din pagina Training, un Admin pornește antrenarea (permisă doar cu o evaluare actuală
care nu este roșie), urmărește progresul, o poate opri și primește un model cu raportul lui,
măsurat o singură dată pe setul fix de test, cu intervale de încredere. Primul model devine
Champion; următoarele devin Challenger și pot fi făcute Champion de un Admin. O antrenare nu
este oprită de nicio limită de timp (dacă sesiunea se încheie, fereastra se blochează și
antrenarea continuă), iar un proiect nu poate fi antrenat din două ferestre deodată.
Protocolul unui pas este în skill-ul `pas`, specificația în `docs/plan.md`.

**Aplicația se pornește cu `start.bat`** din rădăcina repo-ului (dublu clic): construiește
aplicația ca Release și o pornește pe baza din `appsettings.json`, adică `LicentaDb` (vezi
„`start.bat`”, mai jos).

**Schimbările din 2026-12-13** (prag automat, retragerea unui feedback, schema 11, serverul ML
0.10.0) sunt descrise în secțiunea „Pragul automat, retragerea feedback-ului și reparațiile de
după prima antrenare reală”, mai jos.

**Baza reală `LicentaDb` este la schema 12, cea cerută de aplicație.** Sesiunea a adus-o de la
11 la 12 pe 2026-12-14 (migrarea 012, login păstrat; vezi „Baza reală”), de la 9 la 11 pe 2026-12-13 (migrările 010 și 011; vezi „Baza reală”), de la 8 la 9 pe 2026-12-06 (migrarea 009 a Pasului 8 nu fusese aplicată la închiderea pasului; vezi
„Baza reală”), iar de la 6 la 8 pe 2026-12-05, la cererea utilizatorului. **De acum sesiunea o aduce
la zi după fiecare pas care adaugă o migrare, fără a mai întreba** (regula este în `CLAUDE.md`
și în skill-ul `pas`); `-Reset` și orice altă schimbare a datelor cer în continuare confirmare.
Schema 6 a fost adusă pe 2026-12-05, la cererea utilizatorului, cu `.\db\setup.ps1` (migrările
004, 005 și 006, fără ștergere), după o copie de siguranță (vezi „Baza reală”). Aplicația nu a fost pornită pe `LicentaDb` de
sesiune. Ponderile preantrenate noi (MiT-B0 și ResNet-34) sunt deja descărcate
în clona de pe Desktop; în altă clonă se rulează `.\ml\setup.ps1`.

| Pas | Conținut | Stare |
|---|---|---|
| 0 | Fundație: structură, reguli, plan, skill-uri, diagramă, review cod existent | gata |
| 1 | Bază de date nouă, autentificare, sesiuni, roluri Admin/Operator | gata; verificat pe Windows |
| 2 | Scheletul interfeței: WPF-UI, MVVM, navigare pe roluri, limbă en/ro, pagina Users | gata; verificat pe Windows |
| 3 | Serverul Python (FastAPI), pornit la cerere și oprit după inactivitate, GPU, contractul API | gata; verificat pe Windows |
| 4 | Proiecte, import poze OK, unealta Brush, dataset 512×512 | gata; verificat pe Windows, inclusiv cu camera reală |
| 5 | Modulul de evaluare a datasetului | gata; verificat pe Windows cu poze sintetice (pragurile rămân de verificat pe poze reale) |
| 6 | Antrenarea inițială, model Champion v1 | gata; verificat pe Windows cu poze sintetice, inclusiv antrenare completă pe placa video (metricile rămân de văzut pe poze reale) |
| 7 | Inspecție din folder sau cameră live, verdict + overlay, istoric | gata; verificat pe Windows cu poze sintetice și camera laptopului (timpul pe poză și memoria măsurate; de văzut pe poze reale și pe o rulare de ore) |
| 8 | Feedback operator, coadă, prag N, Challenger vs. Champion, promovare | gata; verificat pe Windows cu poze sintetice, inclusiv două re-antrenări complete pe placa video (o promovare nu a fost văzută în aplicație, doar în teste; de văzut pe poze reale) |
| 9 | Camera de rețea (RTSP): cameră IP setată de Admin, păstrată criptat pe stație, folosită în Dataset și Inspection | gata; verificat pe Windows cu un flux RTSP generat pe `127.0.0.1` (neverificat cu o cameră IP reală) |
| 10 | Teste cap-coadă, ghid de instalare, documentație pentru licență | neînceput |

## Ajustări de login și de pagini (2026-12-14, după Pasul 9b)

Cerute de utilizator într-un singur mesaj (nu sunt un pas din plan; branch `ajustari-login-pagini`):

- **Orice parolă:** nevidă, cel mult 128 de caractere (`PasswordRules`); fără lungime minimă și
  fără refuzul parolei egale cu numele. Regula este în `docs/auth.md`.
- **Fără butonul de blocare din bara de titlu.** Apoi, la întrebarea sesiunii, utilizatorul a
  cerut și **scoaterea blocării automate la inactivitate** (cu login-ul păstrat, o repornire o
  ocolea): au dispărut `InactivityMonitor`, `IUserActivity`, setarea `Ui:AutoLockMinutes` și
  mesajul din Settings. Fereastra se mai blochează doar când sesiunea se încheie sub o antrenare;
  cât e deschisă, sesiunea e ținută în viață (verificarea de o dată pe minut) până la durata
  totală, apoi reluată din login-ul păstrat. Branch `dezactivare-blocare-inactivitate`.
- **Sign out în Settings** (nu mai e în bara de titlu); pe ecranul de blocare a rămas.
- **Login păstrat pe calculator** (migrarea **012**, schema **12**): după un login (sau o
  deblocare, sau o schimbare de parolă) aplicația păstrează un token de 32 de octeți, criptat cu
  DPAPI, în `station/remembered-login.bin`; baza ține doar SHA-256 (`dbo.RememberedLogins`,
  procedurile `app.usp_Remember_Create/Resume/Forget`, triggerul
  `dbo.trg_Users_EndRememberedLogins`). La pornire și când sesiunea expiră, aplicația deschide
  singură o sesiune nouă pentru același cont. Login-ul păstrat se pierde la Sign out, la
  dezactivarea contului, la schimbarea sau resetarea parolei, după 90 de zile nefolosit; cel mult
  10 pe cont; e mereu doar al ultimului cont autentificat pe calculator. Un login păstrat al
  altui cont nu preia niciodată o fereastră deschisă (se cere login). Consecință documentată: o
  repornire a aplicației ocolea blocarea la inactivitate (de aceea a fost scoasă). Detalii: `docs/auth.md`, secțiunea
  „Login păstrat pe calculator (migrarea 012)”.
- **Proiectul ales e păstrat** pentru fiecare utilizator, pe calculator
  (`station/last-project-{userId}.txt`, `LastProjectStore`, `ProjectSelection`), și preselectat
  în Projects, Dataset, Training și Inspection.
- **Camera fără model în Inspection:** cu un proiect fără Champion, Start pe cameră doar arată
  imaginea (fără verdict și fără Record) până la Stop.
- **ML Environment în Settings** (card doar pentru Admin); pagina din meniu a dispărut
  (`MlEnvironmentViewModel`, fost `DashboardViewModel`).
- **Pagina de start „Home”** (noul `DashboardViewModel`): proiectele la care utilizatorul are
  acces, cu butoane Inspect și Training (Training doar pentru Admin).
- **Bug reparat: fereastra de login goală după Sign out** (raportat de utilizator, la Operator).
  Reprodus pe o bază de probă cu UI Automation: în ~23% din sign-out-uri (17 din 73) primul
  cadru al ferestrei noi nu ajungea pe ecran; UIA vedea toate elementele, dar se redesenau doar
  căsuțele (cursor, hover). Nu era tema, limba sau Mica. Cauza: `WindowNavigator` închidea
  fereastra veche și îi elibera scope-ul în același pas cu prima prezentare a ferestrei noi.
  Reparația: închiderea și eliberarea se fac după randare (`Dispatcher.BeginInvoke`, prioritate
  Background), urmate de `InvalidateRect` pe fereastra nouă. Se aplică la orice schimbare de
  fereastră (login, Shell, First admin).

Review independent: a găsit și s-au reparat: un login păstrat vechi al altui cont putea prelua
fereastra după o eroare la păstrare; Sign out nu ștergea sigur fișierul (citire eșuată, poartă
ocupată, păstrare în curs); două verificări simultane puteau relua sesiunea de două ori;
fișier/DPAPI pe firul de interfață; curățenia sesiunilor și a auditului rula doar la login cu
parolă (rulează acum și la reluare); salvările rapide ale proiectului puteau păstra o alegere mai
veche; pagina Projects impunea propriul proiect; Record activ în timpul previzualizării.

Verificat: build; suita completă cu SQL pe LocalDB (4840 trecute, 0 eșuate, înainte de
reparațiile din review); după reparații, testele unitare (4470) și testele de integrare de
autentificare (184: RememberedLogin, UserAdmin, Auth), inclusiv cursa fără deadlock și
upgrade-ul 10→11→12 cu date neschimbate. Pe codul final, suita completă cu SQL: 4847 trecute, 0
eșuate (15 sărite: cele care cer serverul ML real). Fereastra de login, după reparație, pe o bază de
probă: 0 ferestre goale în 39 de sign-out-uri ca Operator și 6 ca Admin (înainte ~23%); Sign out,
login din nou și ștergerea login-ului păstrat au mers de fiecare dată. Neverificat în aplicație:
reluarea automată la expirarea sesiunii (doar în teste) și previzualizarea camerei fără model
(doar în teste).

## Ce s-a făcut la Pasul 9b — mai multe camere (2026-12-14)

Cererea utilizatorului (după ce camera de rețea a mers cu un telefon): mai multe camere conectate
și salvate, la „Local” sau „Network” o listă cu numele lor din care se alege, nume obligatoriu la
o cameră de rețea, un tab special în panoul din stânga pentru camere, cu Network și Local.
Branch `pas-9b-camere-multiple`. Contractul: `docs/camera-retea.md`; planul: `docs/plan.md`,
„Pasul 9b”.

**Interpretarea (de confirmat cu utilizatorul dacă voia altceva):** mai multe camere *salvate*,
dintre care se folosește **una o dată** în fiecare pagină (nu inspecție pe mai multe camere în
paralel). Pagina Cameras este doar pentru Admin. Cel mult 16 camere de rețea. Alegerea din
listă nu se salvează (se ține cât rulează aplicația, pe fel de cameră).

- `NetworkCameraStore`: listă de camere (`id`, `name`, adresă, utilizator, parolă) într-un
  singur fișier criptat, forma `v2`; fișierul `v1` al Pasului 9 este citit ca o cameră cu numele
  gazdei (camera telefonului apare ca `192.168.1.102` și poate fi redenumită). Nume obligatoriu,
  unic fără deosebire de litere mari/mici, ≤ 64 de caractere (`NetworkCameraNames`). Parola
  păstrată doar pentru aceeași cameră (același id, gazdă, port, utilizator). Scriere în doi pași
  prin `network-camera.next.bin`; un fișier care există dar nu poate fi citit acum nu este
  niciodată înlocuit.
- `CameraSource.Network(id)`; `ICameraService.ListNetworkCamerasAsync` / `ListLocalCamerasAsync`;
  `Licenta/Services/LocalCameraList.cs` (numele din Windows, DirectShow prin COM).
- Pagina nouă `CamerasPage` + `CamerasViewModel` (după History, doar Admin): fila Network (listă,
  Add camera, editor cu nume, Save, Test connection doar pe ce e salvat, cu mesaj „salvează
  întâi”, Remove cu confirmare, Cancel) și fila Local (lista Windows, Refresh, Test). Cardul
  camerei a fost scos din Settings (Settings a revenit la forma de dinainte de Pasul 9, cu
  reparația derulării păstrată).
- Dataset și Inspection: „Which camera” / „Care cameră”, câte o listă pe fel (o singură listă
  care își schimba elementele la schimbarea felului rămânea goală în WPF).
- Texte noi în engleză și română; fără migrare în bază, fără pachete noi.

### Verificat (pe Windows, 2026-12-14)

- Build: 0 erori, 0 avertismente. `dotnet list … --vulnerable --include-transitive`: nimic.
- Testele C#: 4762 trecute, 0 picate, 3 sărite (aceleași 3 ca înainte), cu testele de integrare
  pe LocalDB (`LICENTA_TEST_SQL`) și cele cu serverul ML real (`LICENTA_TEST_ML`).
- Proba pe flux real (`tools/rtsp-test/probe`, adusă la API-ul nou): 48 de verificări, toate
  trec, între care camera listată după nume fără parolă, o cameră care nu mai e salvată dă „not
  configured” (nu se deschide alta în locul ei) și lista reală a camerelor Windows
  (`0:USB2.0 HD UVC WebCam`).
- Review independent (Opus): trei constatări importante, toate reparate și acoperite de teste:
  parola tastată rămânea în casetă la alegerea altei camere (putea fi salvată la alta); o
  salvare după o citire eșuată (fișier blocat) sau cu o parolă invalidă în fișier putea șterge
  celelalte camere; două scrieri eșuate la rând puteau șterge singura copie. Plus: excepții COM
  care puteau scăpa din lista camerelor locale, o sursă de anulare rămasă în Dataset, alegerea
  pierdută după o listă goală o clipă, sarcina listei locale neobservată, numele `Camera`
  scris în cod la migrare. Lăsate: „Test connection” cu o parolă tastată nesalvată testează
  parola salvată (mesajul „salvează întâi” apare doar la nume/adresă/utilizator schimbate).
- Două teste vechi (`No_picture_is_taken_while_the_stream_is_being_reopened`,
  `A_watched_camera_shows_when_its_stream_is_being_reopened_and_when_it_is_back`) au picat câte o
  dată în rulări complete făcute în paralel cu proba din aplicație: cursă în test (fără fir de
  interfață, notificarea vine pe alt fir, o clipă după steag); testele așteaptă acum ambele.
- Cu `. .\tools\test-sql.ps1 start` în aceeași fereastră, `$ErrorActionPreference` rămâne
  `Stop`: un `dotnet test` cu ieșire pe stderr se oprește la prima linie `[FAIL]`. Pentru o
  rulare completă de citit la sfârșit: `$ErrorActionPreference = 'Continue'` după pornire.
- Proba din aplicație (subagent, UI Automation, bază de probă `LicentaVerify9c`, ștearsă;
  `LicentaDb` neatinsă): A–L trec — meniul și filele, editorul (nume lipsă, nume dublat,
  salvare, test 640 × 480), caseta de parolă golită la altă cameră / Add / Cancel, ștergerea cu
  confirmare, camera locală după nume (test 640 × 480), Dataset și Inspection cu lista după
  nume, textele în română, Operatorul fără Cameras, logul fără nume, adresă sau parolă. A găsit
  lista „Which camera” goală după schimbarea felului (reparat cu câte o listă pe fel) și
  elementele listei citite de UI Automation ca înregistrare (reparat: numele camerei).
- A doua probă din aplicație (`LicentaVerify9d`, ștearsă), pe build-ul cu reparația: lista
  „Which camera” arată camera aleasă la fiecare schimbare Local ↔ Network (de trei ori, în
  Dataset și Inspection), după plecarea din pagină și după schimbarea limbii; „Open camera”
  deschide camera aleasă (conexiune doar pe portul ei); elementele listei din Cameras sunt
  citite ca „Line 1” / „Line 2”. Rămas (doar accesibilitate): după ce lista de rețea este
  reîncărcată (întoarcerea din Cameras, schimbarea limbii), UI Automation nu raportează
  selecția până la prima deschidere a listei, deși pe ecran camera aleasă apare.
- Proba pe flux real rulată din nou pe codul final: toate cele 48 de verificări trec.

**Neverificat:** citirea fișierului `v1` din aplicație (criptat pe cont; acoperită de teste),
o cameră cu utilizator și parolă salvată din pagina Cameras (acoperită de teste și de proba pe
flux), o cameră IP reală.

**De făcut de utilizator:** la prima pornire, camera telefonului apare în Cameras → Network cu
numele `192.168.1.102`; poate fi redenumită acolo. Fără migrare: `LicentaDb` nu are nimic de
adus la zi.

## Ce s-a făcut la Pasul 9 — camera de rețea (RTSP), 2026-12-14

Cerut de utilizator după o discuție despre „IoT” (2026-12-14): din patru extensii propuse
(cameră IP prin RTSP, publicarea rezultatelor prin MQTT, declanșare de la un senzor sau PLC,
comandă spre un actuator), utilizatorul a ales doar primele două, apoi a cerut **doar camera
IP, implementare completă**. MQTT și un server web propriu (broker MQTTnet + pagină, proiect
`Licenta.Hub`) au fost discutate, nu fac parte din pas și nu se încep fără o cerere nouă.
Vechiul Pas 9 (finalizarea) a devenit Pasul 10. Contractul este în `docs/camera-retea.md`,
specificația în `docs/plan.md`, „Pasul 9”.

**Decizii luate de sesiune** (utilizatorul nu a ales explicit între variante; s-au luat cele
recomandate în plan, de confirmat de el):

- o singură cameră de rețea **pe stație** (calculator + cont Windows), nu pe proiect, fără
  migrare; setările în `station/network-camera.bin` sub rădăcina de date, criptat cu DPAPI;
- doar un **Admin** o setează din Settings (card nou); Operatorul doar alege „Local” / „Network”;
- utilizator și parolă opționale, în câmpuri separate, niciodată în adresă; parola păstrată se
  refolosește doar pentru aceeași schemă, gazdă, port și utilizator;
- 3 redeschideri (pauză 2 s) de la ultimul cadru primit, apoi camera se închide cu mesaj; cât se
  reconectează, un avertisment peste imagine; camera de rețea este alegerea implicită.

Ce s-a făcut:

- `Licenta.Core/Camera/`: `CameraSource`, `CameraOpenStatus` / `CameraOpenResult`,
  `NetworkCameraAddress` (doar `rtsp://` / `rtsps://`; refuză utilizator în adresă, fragment,
  caractere invizibile, `%` în gazdă, segmente `.` / `..`), `NetworkCameraStore`
  (`INetworkCameraStore`, fișierul criptat, doar Admin scrie); `Security/ISecretProtector.cs`;
  `Logging/CoreLog.Camera.cs` (8100–8104); `AddLicentaStation()`.
- `ICameraService.OpenAsync(CameraSource)` cu stare (`Opened`, `NotFound`, `NotConfigured`,
  `Unreachable`), `GetNetworkCameraAsync`; `ICameraSession.Lost`, `IsReconnecting`,
  `ReconnectingChanged`.
- `Licenta/Services/OpenCvCameraService.cs` rescris: RTSP prin FFmpeg-ul livrat cu OpenCvSharp
  (niciun pachet nou), TCP, limite 8 s la deschidere și 5 s la citire, cadre validate ca
  mărime, reconectare, `Lost` (și pentru camera locală care nu mai trimite nimic: înainte
  rămânea o poză înghețată fără mesaj), fluxul FFmpeg atins doar de firul care îl citește;
  `DpapiSecretProtector.cs`.
- Paginile: cardul „Network camera” în Settings (Save, Test connection, Remove, „Remove the
  saved password”); alegerea „Local” / „Network” în Dataset și Inspection
  (`CameraChoiceViewModel`); avertismentul de reconectare peste imagine; „Take picture” blocat
  cât se reconectează; plecarea din Dataset în timpul deschiderii anulează deschiderea.
- Pagina Settings nu mai are un `ScrollViewer` propriu: cel interior primea înălțime nelimitată
  și lua rotița mouse-ului de la cel al navigației, deci pagina nu se derula cu rotița (exista
  și înainte de pas; acum conta, cardul camerei stă sub marginea ferestrei). **Pagina Dashboard
  are aceeași structură** (neschimbată; de văzut dacă îi lipsește derularea cu rotița).
- `tools/rtsp-test/`: `server.py` (server RTSP minim, doar pe `127.0.0.1`, Motion JPEG 640×480
  peste TCP, opțiuni pentru parolă, conexiune închisă, flux care tace, interogare așteptată) și
  `probe/` (program care conduce `OpenCvCameraService` real pe acel server; nu face parte din
  `Licenta.slnx`, se rulează de mână: comanda este în `tools/rtsp-test/README.md`).
- Teste noi: `Licenta.Tests/Camera/` (adresa, depozitul, înregistrarea peste fișiere reale),
  `ViewModels/CameraChoiceViewModelTests.cs` și cazuri noi în testele paginilor Dataset,
  Inspection și Settings.

Verificat (pe Windows, 2026-12-14, pe codul final):

- Build: 0 erori, 0 avertismente. Niciun pachet nou; `dotnet list … --vulnerable
  --include-transitive`: nimic, pentru `Licenta.Core` și `Licenta`.
- Testele C#: 4724 trecute, 0 picate, 3 sărite (aceleași 3 ca înainte de pas), cu testele de
  integrare pe LocalDB (`LICENTA_TEST_SQL`) și cele cu serverul ML real (`LICENTA_TEST_ML`).
  O rulare anterioară, întreruptă de oprirea calculatorului, avea un test de concurență pe bază
  (`Adds_lists_and_champion_changes_do_not_deadlock`) picat; trece singur și în rularea completă.
- Proba pe flux real (`tools/rtsp-test/probe`, serviciul real de cameră, FFmpeg real): toate
  cele 45 de verificări trec — flux fără parolă (640×480, ~17 cadre/s), cu parolă bună,
  greșită și lipsă, cuvinte de transport în interogare (`udp`, `multicast`, `http`) care nu
  schimbă transportul, port închis (8,0 s), interlocutor care nu răspunde (8,1 s), anularea
  deschiderii (imediată), flux rupt și redeschis, cameră pierdută (anunțată după ~30 s),
  închidere în timpul unei citiri blocate (2,5 s), nimic secret în log.
- Proba din aplicație (subagent, UI Automation, bază de probă `LicentaVerify9`, ștearsă;
  `LicentaDb` neatinsă), pe build-ul de dinaintea reparațiilor de după review: cardul din
  Settings (adrese refuzate, salvare, test 640 × 480 în 3 s, parolă păstrată sau pierdută,
  fișierul fără nimic în clar), camera indisponibilă anunțată în ~8 s fără blocarea ferestrei,
  previzualizarea și o poză luată în Dataset, avertismentul de reconectare și închiderea după
  29 s, camera locală (webcam-ul laptopului) ca înainte, Operatorul fără card, ștergerea,
  textele în română, logul fără secrete. Problemele găsite (derularea din Settings, alegerea
  implicită după o cameră setată din nou, pagina care sărea la fiecare avertisment, adresa din
  Inspection pe rândul al doilea, „Take picture” în timpul reconectării, deschiderea eșuată
  nelogată) au fost reparate. A doua probă din aplicație (bază `LicentaVerify9b`, ștearsă), pe build-ul final: toate cele 7
  verificări trec — Settings se derulează cu rotița până la cardul camerei; „Remove the saved
  password” salvează camera fără parolă; camera setată din nou este alesă implicit în Dataset
  și Inspection; avertismentul de reconectare apare peste imagine, butoanele nu se mișcă,
  „Take picture” este blocat cât apare; plecarea din Dataset în timpul deschiderii nu lasă
  nicio cameră deschisă și niciun mesaj târziu; adresa din Inspection stă sub cele două
  opțiuni; câte o linie în log pentru fiecare deschidere eșuată, fără nimic secret.
- Review independent (Opus): nimic critic; o constatare importantă (camera de rețea putea rămâne
  deschisă în spatele altei pagini dacă pagina Dataset era părăsită în timpul deschiderii) și
  mai multe minore, reparate: buget de redeschideri numărat de la ultimul cadru (codul permitea
  până la 9), sesiunea verificată în bază înaintea unei salvări sau ștergeri, parola nu mai este
  scoasă din fișier la fiecare vizită a unei pagini, anularea nu mai poate lăsa stația fără
  cameră, „Remove the saved password”, validări mai stricte ale adresei, niciun cadru anunțat
  după închidere. Trecute ca limite în `docs/camera-retea.md`: redirecționările RTSP urmate de
  FFmpeg cu aceleași date de autentificare, căutarea DNS neacoperită de limita de 8 s,
  dependența de `OPENCV_FFMPEG_CAPTURE_OPTIONS` pentru TCP.

**Neverificat:** o cameră IP reală (H.264/H.265, autentificare Digest, rezoluții mari),
`rtsps://` (acceptat, certificatul neverificat de FFmpeg), avertismentul de reconectare în
pagina Inspection în timpul unei inspecții (cere un model antrenat; acoperit de teste),
pagina Dashboard la derularea cu rotița.

**De făcut de utilizator:** o probă cu o cameră IP reală sau cu un telefon cu o aplicație de tip
„IP camera” (Settings → Network camera → adresa RTSP a dispozitivului → Test connection, apoi
Dataset și Inspection). Fără migrare: `LicentaDb` nu are nimic de adus la zi.

Mărunte observate și lăsate așa: „Remove” din cardul camerei nu cere confirmare (camera se
poate seta din nou oricând); după o salvare refuzată caseta de parolă este golită.

## A doua antrenare reală pe MetalParts (2026-12-13 → 14): rezultatul și datele pentru analiză

Utilizatorul a antrenat din nou MetalParts din aplicație, pe `LicentaDb`, cu regula automată a
pragului (rularea 2, același dataset și același seed ca rularea 1), și a cerut sesiunii să
noteze tot ce trebuie pentru o analiză „ce putem îmbunătăți”. **Analiza nu este făcută**; datele
și întrebările ei sunt în `docs/analize/2026-12-14-metalparts-antrenare-2/note.md`, cu
rapoartele, `meta.json`, predicțiile pe fiecare poză ale ambelor modele și telemetria plăcii
alături. Sesiunea doar a citit din `LicentaDb` și din folderul de date.

Pe scurt (măsurat de antrenare, pe setul fix de test, 77 OK + 53 defect):

- Rularea 1 (0.8.0, prag 0.038): 53 prinse, 0 ratate, **45 piese bune respinse**, 65.4 %.
- Rularea 2 (0.10.0, prag automat 0.475): 51 prinse, **2 ratate**, **2 respinse**,
  **96.9 % [92.3 – 99.2]**, AUROC 0.9988. Chipping apare acum pe hartă: tip corect 25 din 27,
  IoU 0.469 (era 0); Porosity IoU 0.857. Durata 2 h 39 min (+11 %).
- Ținta de 99 % nu este susținută și nu poate fi cu 130 de poze de test.
- **Modelul 2 este Challenger; Champion-ul este încă modelul 1.** Utilizatorul îl promovează
  din pagina Training („Make champion”) dacă vrea; sesiunea nu a schimbat nimic.

Ce a ieșit din diagnostic (modelele rulate din nou pe toate pozele; nu sunt numere oficiale):

- Cele 4 greșeli de test au același tipar: doar U-Net++ vede ceva, SegFormer tace, PatchCore
  este în zona normală. Trei sunt în seria cu lumină variabilă.
- Aproape tot câștigul de acuratețe vine din regula pragului; reparația SegFormer a adus harta
  de Chipping.
- Poze de antrenare de privit, posibil etichetate greșit: 25, 105, 230 (OK, dar ambele rețele
  indică defect), 141, 215; măști de verificat: 385, 526, 576.
- Placa a stat la 85 – 89 °C tot timpul, iar memoria ei a urcat de trei ori la 7.2 – 7.9 GB
  din 8 GB.
- Lipsesc, pentru o analiză completă: predicțiile out-of-fold pe poză, timpul pe etapă și
  curbele de învățare (jobul de antrenare nu le păstrează).

## Pragul automat, retragerea feedback-ului și reparațiile de după prima antrenare reală (2026-12-13, după Pasul 8)

Utilizatorul a ales dintr-o listă propusă de sesiune ce se face înainte de a antrena din nou
MetalParts. Totul este pe branch-ul `pas-8-feedback-reantrenare`, adus apoi în `master`.

Ce s-a schimbat:

- **Pragul automat (regula „echilibrată”), implicit.** Parametrul `max_miss_rate_permille` al
  jobului `training` poate fi `null`: pragul este atunci probabilitatea de defect la care suma
  dintre rata defectelor ratate și rata pieselor bune respinse, pe predicțiile out-of-fold, este
  cea mai mică (comparată exact, în întregi; la egalitate, cele mai puține defecte ratate).
  Limita de ratări rămâne ca opțiune. Raportul are `validation.threshold_rule` și
  `validation.balanced` (mereu prezent), iar tabelul pragului are întâi rândul „Automat”.
  Pagina Training are alegerea „Automat (echilibrat)” / „Limită de defecte ratate (%)”.
  **Migrarea 010**: `TrainingRuns.MaxMissRatePermille` poate fi NULL (= automat). Serverul ML
  este la **0.10.0**; rapoartele 0.8.0 și 0.9.0 păstrate se citesc ca înainte.
- **Înregistrarea rezultatului unei antrenări se repetă** când baza nu răspunde exact la
  sfârșit: `usp_TrainingRuns_Complete` recunoaște un apel repetat cu aceleași valori (același
  răspuns, nimic scris), iar `TrainingService` mai încearcă de 10 ori în circa 3 minute, doar la
  erori trecătoare, fără să șteargă folderul modelului cât rezultatul este necunoscut. Dacă baza
  lipsește mai mult, rezultatul nu mai este înregistrat (`docs/antrenare.md`, „Limite
  cunoscute”).
- **SegFormer învață acum ciobiturile: `dice_present_only`** (`training/segtrain.py`, doar în
  rețeta SegFormer). Cauza găsită prin experimente pe pozele de antrenare ale MetalParts (o parte
  ținută deoparte): termenul Dice al pierderii, pe un lot fără niciun defect de un anumit tip,
  este minimizat ducând probabilitatea acelui tip la zero; tipul mic și cu contrast slab nu își
  mai revine. Cu termenul vechi „Chipping” a rămas mort în 4 din 5 rulări (IoU 0,00–0,02), cu
  cel nou a fost învățat în 5 din 5 (IoU 0,28–0,46; 2 părți, 2 seed-uri), „Porosity” neschimbat
  (0,81–0,85). Excluse prin măsurare: pasul de ieșire al rețelei, augmentarea, ponderile
  preantrenate, precizia mixtă. U-Net++ păstrează termenul vechi (nu a fost măsurat cu cel nou pe
  60 de epoci). **Efectul asupra ansamblului întreg nu a fost măsurat**: se vede la următoarea
  antrenare a MetalParts. Scripturile și curbele au fost într-un folder temporar, nu sunt în repo.
- **Unde se duce timpul unei antrenări** (8578 s pe MetalParts): circa 98,5% este antrenarea
  celor 12 rețele de segmentare (U-Net++ ~70%, SegFormer ~29%); PatchCore ~1%. Nicio scurtare
  fără cost de calitate nu a fost găsită (oprirea mai devreme și mai puține epoci au dat epoci
  păstrate mai slabe), deci nu s-a schimbat nimic. Cu un joc pe placa video, un pas de antrenare
  durează dublu.
- **Mărimea setului de test în evaluarea datasetului** vine acum din același interval exact ca
  pagina Training (99% → 368, nu 300, pentru orice țintă). O evaluare făcută înainte rămâne „la
  zi” cu cifra veche până este rulată din nou (ștampila nu include regula; ar cere o migrare).
- **Testele C# care pornesc serverul Python rulează pe rând** (colecția xUnit `MlServerTests`,
  cu un test de pază). Suita completă trece acum dintr-o singură rulare.
- **Retragerea unui feedback** (`docs/feedback.md`; **migrarea 011**, `usp_Feedback_Undo`,
  tabela `FeedbackUndos`): butonul „Undo” de pe cardul de feedback, cu confirmare. Îl poate
  folosi cine a dat feedback-ul sau un Admin, cât timp poza nu a fost luată de o re-antrenare,
  nicio antrenare reușită nu a pornit după ce a fost dată și nu rulează nimic pe proiect.
  Retragerea numește feedback-ul (`FeedbackId`), șterge exact poza adăugată de el și poate fi
  repetată fără efecte dacă primul răspuns s-a pierdut. O rulare rămasă „running” după o cădere
  blochează retragerea până la următoarea pornire de antrenare.
- **Rândul ales în pagina Inspection rămâne în listă** cât este selectat sau deschis în Brush;
  limita de 500 se aplică celorlalte.
- **O interblocare veche reparată**: `usp_Retraining_Queue_List` (re-scrisă în 011 cu
  `FORCESEEK` pe `IX_FeedbackItems_Project`) se putea bloca reciproc cu ștergerea unui feedback.
- **Mărunte**: contrastul rândului selectat din lista paginii Dataset (stilurile
  `ListTitleText` / `ListSecondaryText` sunt acum în `App.xaml`), ora locală în numele pozei de
  la cameră, textul „Images: N (…)”, editorul mai lat cu panoul camerei deschis.

Verificat (pe Windows, 2026-12-13, pe codul final):

- Build: 0 erori, 0 avertismente. Niciun pachet nou.
- Suita Python completă, pe placa video: 1159 trec, 7 sărite.
- Suita C# completă **într-o singură rulare**, cu `LICENTA_TEST_SQL` (LocalDB) și
  `LICENTA_TEST_ML`: 4511 trec, 0 picate, 3 sărite (legături simbolice), 5 min 23 s. Testele cu
  serverul Python real, singure: 15 din 15 în 2 minute.
- Două review-uri independente (Opus): nimic obligatoriu. Aplicate: retragerea legată de
  `FeedbackId` și repetabilă, refuzul după o antrenare reușită, citirea mai strictă a raportului
  (`balanced` chiar optim, exact ratele documentate, un rezultat proaspăt ținut la contractul
  curent), textele avertismentelor și termenii.

Proba din aplicație (subagent, prin UI Automation, pe o bază de probă cu poze sintetice; două
antrenări de câte 21 de minute; `LicentaDb` neatinsă, totul șters la final): văzute alegerea
„Automat” implicită și revenirea la ea la schimbarea proiectului, pragul, tabelul și istoricul
pentru ambele reguli, retragerea unui feedback (OK și NOK, ca Admin și ca Operator, refuzul
pentru altcineva, în timpul unei antrenări și după una), rândul ales păstrat peste 500 de
rezultate, contrastul rândului selectat din lista Dataset (8,2:1 întunecat, 5,1:1 luminos),
„Images: 1 (…)”, ora locală în numele pozei de la cameră, cifra 368 în toate cele trei locuri;
migrările 010 și 011 aplicate curat pe o bază nouă și pe una de schema 9 cu date. Proba a găsit
două probleme de așezare în pagina Training la mărimea implicită a ferestrei, reparate apoi:
tabelul pragului era tăiat în dreapta (acum regula are rândul ei, iar cele trei numere stau sub
ea; coloanele paginii sunt 270 / * / 290) și istoricul antrenărilor nu avea loc sub cardul de
re-antrenare (cardul este cât conținutul lui, dar cel mult înălțimea coloanei minus 172, prin
`RemainingHeightConverter`, și derulează în interior; caseta de prag și butoanele sunt primele
în card, explicația și lista re-antrenărilor după ele; istoricul are mereu cel puțin 130 de
unități). Ambele reparații au fost văzute apoi în aplicație, pe o bază de probă cu rânduri
scrise prin SQL (fără antrenare): la 1240×780 tabelul are 288 din 361 de unități, butoanele
cardului sunt vizibile fără derulare, istoricul are 135 de unități (cam o rulare odată); într-o
fereastră înaltă nu rămâne spațiu gol. La mărimea minimă a ferestrei (960×620) pagina rămâne
înghesuită (coloana modelului are 81 de unități), ca înainte.
Nevăzute: avertismentul de piese bune respinse pe un model real (doar pe un raport modificat de
mână), retragerea feedback-ului altui utilizator fără schimbarea proprietarului în bază (un
utilizator nu vede rezultatele altuia), o re-antrenare care ia o poză confirmată, o promovare.
Observații mărunte nereparate: lista de rezultate a paginii Inspection are un rând și jumătate
la mărimea implicită; al doilea rând al intrărilor neselectate din lista Dataset este palid pe
tema luminoasă; cu panoul camerei deschis editorul are 385 de unități lățime; după o antrenare
cu limită, pagina păstrează alegerea „Limită” până la schimbarea proiectului.

Rămas de făcut sau de știut:

- **Proiectul MetalParts trebuie antrenat din nou de utilizator** (a cerut să o facă el), cu
  regula automată: abia atunci se vede efectul pragului nou, al hărții și al reparației SegFormer
  pe ansamblul întreg. Placa video trebuie ținută liberă.
- **Aceeași piesă în antrenare și în test, pe MetalParts** (punctul 15 din lista utilizatorului):
  numele fișierelor nu identifică piesa (numărul de la sfârșit nu se potrivește între serii),
  iar setul de test al proiectului nu se mai poate schimba. Nehotărât ce se face.
- Schimbarea pragului unui model fără antrenare nouă (punctul 4) și schimbarea parolei la
  primul login nu au fost cerute.

## Prima antrenare pe poze reale: harta comună și tabelul pragului (2026-12-12, după Pasul 8)

Utilizatorul a antrenat proiectul „MetalParts (RobustAD)” din `LicentaDb` (644 de poze reale de
2681×1500: 382 OK, 131 „Chipping”, 131 „Porosity”; test 77 OK + 53 cu defect; 2 ore și 23 de
minute) și a întrebat de ce rezultatul este slab și de ce unele poze sunt semnalate ca prea
întunecate sau prea luminate. Sesiunea a citit baza și fișierele (fără nicio scriere) și a rulat
modelul salvat pe toate pozele, dintr-un script de probă din afara repo-ului.

Ce s-a găsit:

- **Modelul separă bine, pragul era problema.** Pe test: 53 din 53 defecte prinse, dar 45 din 77
  piese bune respinse (acuratețe 65%), cu AUROC 99,85%. Pragul ales (0,038, la 10‰ ratări
  permise) este sub probabilitatea mediană a unei piese bune (0,043). Regula „cel mult 2 din 209
  defecte ratate în validare” lasă pragul la al treilea cel mai greu defect, iar câteva ciobituri
  de câțiva pixeli (mediana 59 de pixeli în copia de 512×512, minimum 7) sunt invizibile.
  Raportul antrenării spunea deja 167 din 305 piese bune respinse în validare, dar pagina nu
  atrăgea atenția. (Ca diagnostic, nu ca măsurătoare de raportat: același model la pragul 0,2 ar
  greși 5 poze de test, la 0,5 trei.)
- **Tipul „Chipping” nu apărea niciodată pe hartă** (tip corect la 0 din 27 de poze de test, IoU
  0): SegFormer nu a învățat deloc ciobiturile (probabilitate 0,000), iar media celor două
  rețele îl lăsa să anuleze U-Net++, care singur le marchează în 27 din 27 (IoU 0,40).
- **Avertismentele de luminozitate sunt corecte și fără legătură cu rezultatul**: cele 30 de poze
  semnalate sunt toate din seria `Lighting_Ambient_Light_Var` a setului (lumină schimbată
  intenționat; se schimbă și piesa, nu doar fundalul), iar respingerile false sunt împărțite egal
  între serii.

Ce s-a schimbat (cerut de utilizator: „repară ambele”, cu sub-agenți):

- **Harta comună, `class_networks`** (`docs/antrenare.md`, „Harta comună”): pentru fiecare tip
  de defect, rețelele care dau harta se aleg pe predicțiile out-of-fold din validarea
  încrucișată (IoU pentru media celor două, doar SegFormer, doar U-Net++; implicit ambele, o
  singură rețea doar când depășește media cu mai mult de 0,05) și se scriu în `meta.json`
  (`fusion_networks`). Modelele deja antrenate (`mean_probability`) se încarcă și prezic exact
  ca înainte; verdictul nu depinde de hartă. O primă variantă (reuniunea celor două rețele) a
  fost aruncată: readucea ciobiturile, dar scădea IoU-ul porozității de la 0,823 la 0,530.
- **Tabelul pragului**: rezultatul jobului `training` are `validation.tradeoff` (prag, defecte
  ratate și piese bune respinse pentru ratele 0, 5, 10, 20, 30, 50, 100‰ și rata jobului, pe
  aceleași probabilități out-of-fold ca pragul). Pagina Training arată un avertisment când cel
  puțin 10% din piesele bune sunt respinse în validare (și pentru rapoartele vechi) și tabelul
  dedesubt. Regula pragului a rămas aceeași; pragul unui model nu se schimbă după antrenare.
- Serverul ML este la versiunea 0.9.0. Nicio migrare: schema rămâne 9, raportul unui model
  păstrat de o versiune mai veche se citește în continuare.

Verificat (pe Windows, 2026-12-12):

- Build: 0 erori, 0 avertismente. Niciun pachet nou.
- Suita Python completă: 1085 trec, 7 sărite; după ea s-au adăugat doar două teste
  (`test_training_pipeline.py` și `test_training_metrics.py`: 103 trec).
- Suita C# pe codul final, în două rulări: cu `LICENTA_TEST_SQL` (LocalDB), fără serverul ML:
  4249 trec, 14 sărite, 0 picate; testele cu serverul Python real (`Integration.Ml*`, cu
  `LICENTA_TEST_ML`): 11 din 11 trec. **Într-o singură rulare cu ambele variabile, suita a avut
  de trei ori câte 3–6 picări prin expirarea timpului** (SQL și ML, de fiecare dată alte teste):
  cele patru antrenări de test pornite în paralel umplu placa video (7,6 din 8 GB, la fel și pe
  codul vechi), iar după ore de lucru la 100% aceleași teste au durat pe codul vechi 11 minute
  în loc de 4. De rulat suita completă pe calculatorul odihnit, fără aplicația deschisă.
- Pe modelul salvat, doar pe pozele de antrenare (rețelele finale, deci nu out-of-fold), cu
  „Chipping” ascultând doar de U-Net++: IoU Chipping 0,001 → 0,476, Porosity 0,823 → 0,823;
  poze OK cu pixeli marcați: 1 → 12 din 305 (mediana 13 pixeli).
- Review independent (Opus): nimic obligatoriu; cele cinci observații mici au fost aplicate
  (două teste noi, textul avertismentului la rata maximă, acordul din tabelul în română).

Rămas de făcut sau de știut:

- **Pagina Training nu a fost văzută în aplicație** (avertismentul, tabelul, tema întunecată):
  doar build și teste de view-model.
- **Proiectul MetalParts trebuie antrenat din nou** ca să primească harta nouă și tabelul;
  Champion-ul de acum rămâne cu pragul 0,038 și fără „Chipping” pe hartă. La deschiderea paginii
  Training avertismentul apare deja pentru el (167 din 305).
- Pe poze OK, tipul ascultat de o singură rețea nu mai este „vetoat” de cealaltă: pot apărea
  câțiva pixeli marcați pe o piesă bună (verdictul nu se schimbă).
- Defectele de câțiva pixeli rămân la limita rezoluției de lucru (512×512); zona de interes nu
  ajută când piesa umple deja cadrul. O rezoluție mai mare sau împărțirea în bucăți este o
  schimbare de arhitectură, nehotărâtă.
- În acest set aceeași piesă apare în mai multe serii (lumină, poziție, rotație), deci poate fi
  și în antrenare, și în test (văzut: id 526 și 598); amprenta nu le grupează. Cifrele de test
  pot fi optimiste pentru el.
- SegFormer nu învăța ciobiturile: cauza a fost găsită și reparată pe 2026-12-13 (vezi secțiunea
  de mai sus).

## `start.bat` (2026-12-06, după Pasul 8)

Cerut de utilizator: un fișier `start` în folder, cu care pornește aplicația.

- `start.bat`, în rădăcina repo-ului: rulează `dotnet build Licenta\Licenta.csproj -c Release`
  (câteva secunde când nu s-a schimbat nimic) și pornește
  `Licenta\bin\Release\net10.0-windows\Licenta.exe`. Release, ca să nu împartă folderul cu
  build-ul Debug în care probele sesiunii pun un `appsettings.Local.json` spre o bază de probă.
  Dacă aplicația rulează deja, nu mai construiește (fișierele sunt ținute) și pornește direct
  executabilul, care afișează singur mesajul „rulează deja”. Fără SDK pornește un build mai
  vechi, dacă există; un build eșuat nu pornește nimic și lasă fereastra deschisă cu mesajul.
- Nu atinge baza de date: migrările rămân la `db\setup.ps1` (rulat de sesiune după fiecare pas).
- `.gitattributes`: `*.bat` și `*.cmd` au mereu sfârșit de linie CRLF.
- **Verificat pe Windows, pe o bază de probă** (`LicentaVerifyStart`, schema 9, ștearsă la
  sfârșit): primul build Release are 0 erori și 0 avertismente; `start.bat` a deschis fereastra
  „Create the first administrator”; pornit a doua oară, a afișat „The application is already
  running on this computer…”. Sesiunea nu a pornit aplicația pe `LicentaDb`.
- De știut: în shell-ul sesiunii `cmd /c start.bat` nu găsește fișierul
  (`NoDefaultCurrentDirectoryInExePath` este setat); se rulează cu `.\start.bat`. La dublu clic
  nu contează.

## Avertismentul „proiectul nu are tipuri de defecte” (2026-12-06, după Pasul 8)

Raportat de utilizator la prima folosire pe `LicentaDb`: „dacă am făcut o poză cu camera nu
merge brush-ul, nu pot selecta tipul de eroare”. Cauza (citită din bază, fără a o schimba):
proiectul lui nu avea niciun tip de defect; tipurile se adaugă în pagina Projects. Pagina
Dataset spunea asta doar într-un rând de sub poză, ușor de ratat, iar lista „Defect type” era
pur și simplu goală.

- **Reparat:** pagina Dataset arată sus, sub butoane, o bară galbenă (`DefectTypesWarningBar`)
  cât proiectul ales nu este arhivat și nu are niciun tip de defect activ, indiferent dacă este
  aleasă o poză; textul spune unde se adaugă tipul. `DatasetViewModel.DefectTypesWarning`
  (gol până când tipurile au fost citite, gol dacă citirea a eșuat), textul
  `Dataset_Warning_NoDefectTypes` (en + ro). Rândul de sub poză a rămas.
- **Verificat:** build cu 0 avertismente; 6 teste noi în `DatasetViewModelTests`; suita C# fără
  SQL și ML: 3862 trec, 229 sărite, 0 picate (baza și serverul ML nu au fost atinse de
  schimbare). În aplicație, pe o bază de probă (`LicentaVerifyWarn`, ștearsă): proiect nou fără
  tipuri → bara apare în pagina Dataset; după adăugarea unui tip în Projects și revenire, bara
  dispare. Fără review independent (schimbare mică, doar de afișare).
- De hotărât de utilizator: adăugarea unui tip de defect direct din pagina Dataset, fără drumul
  prin Projects (nu s-a făcut).

## Ce s-a făcut la Pasul 8

Contractul pasului este `docs/feedback.md` (decizii, fișiere pe disc, migrarea 009, jobul
`model_evaluation`, serviciile, paginile); abaterile de la plan sunt în `docs/plan.md`, „Pasul
8 — Cum s-a făcut”. Locul fiecărui fișier este în skill-ul `harta-proiect`.

- **Feedback (pagina Inspection).** Pe un rezultat înregistrat, utilizatorul (Operator sau
  Admin) confirmă OK sau NOK, o singură dată. La NOK se deschide Brush-ul rapid, cu harta
  prezisă deja desenată; se poate salva și fără niciun pixel marcat. Poza confirmată este copiată
  în dataset de `IFeedbackService` (fișierele întâi, apoi rândul) și intră **mereu în antrenare**:
  partea o scrie baza (`usp_Feedback_Add`), nu aplicația. Este refuzată (feedback-ul rămâne
  înregistrat, poza nu intră) când proiectul are deja aceeași poză sau când este aproape identică
  cu o poză din setul de test (distanță Hamming ≤ 5 între amprente).
- **Coada și pragul.** `Projects.RetrainThreshold` (implicit 50, 0 = niciodată automat), schimbat
  de Admin din cardul nou al paginii Training. Cardul arată câte poze confirmate așteaptă și
  lista re-antrenărilor, cu cele două rezultate comparate.
- **Re-antrenarea** (`IRetrainingService.RunAsync`, doar Admin): `_Begin` (consumă pozele în
  așteptare, reține Champion-ul și amprenta setului de test) → evaluarea datasetului dacă nu e la
  zi (roșu = eșec) → antrenarea unui Challenger cu seed-ul și rata Champion-ului → **Champion-ul
  măsurat din nou pe setul de test de acum** (jobul nou `model_evaluation`, cu același cod ca
  etapa de test a antrenării) → `_Complete`, unde **baza aplică regula de promovare** într-o
  singură tranzacție: promovat dacă nu ratează mai multe defecte decât Champion-ul **și**
  clasifică corect mai multe poze de test; altfel Champion-ul rămâne. Baza refuză comparația dacă
  s-a schimbat Champion-ul sau setul de test, ori dacă modelul numit nu vine din această
  re-antrenare. Champion-ul vechi rămâne arhivat și poate fi readus cu „Make champion”.
- **Pornirea automată** (`IRetrainingTrigger`, implementat de view-model-ul paginii Training):
  cerută de bucla ferestrei principale (cam o dată pe minut), după oprirea unei inspecții și
  după feedback-ul care atinge pragul; pornește doar cu un Admin autentificat, fereastra
  deblocată și nimic altceva în lucru. Un proiect a cărui re-antrenare automată nu a reușit nu
  este reîncercat până nu i se schimbă coada.
- Serverul ML este la versiunea 0.8.0 (jobul `model_evaluation`, `docs/api.md`). Schema bazei
  este 9.

### Verificat la Pasul 8 (pe Windows, 2026-12-06)

- Build: 0 erori, 0 avertismente.
- Suita C# completă cu `LICENTA_TEST_SQL` (LocalDB) și `LICENTA_TEST_ML`, pe codul final:
  **4197 trec, 3 sărite (legături simbolice), 0 picate**, în 5 minute și 32 de secunde. Rulările
  de dinainte au avut una sau două picări în testele vechi „secrete în planuri”, de fiecare dată
  la verificarea lor prealabilă; cauza a fost găsită și reparată (mai jos, „Testele «secrete în
  planuri»”).
- Suita Python completă: 1067 trec, 7 sărite (17 minute, în paralel cu testele C#).
- Testul C# care pornește serverul real pentru `model_evaluation`
  (`MlModelEvaluationIntegrationTests`) a rulat efectiv și trece.
- Pachete: nicio vulnerabilitate cunoscută în cele trei proiecte .NET. Fișierele de versiuni
  Python nu s-au schimbat.
- Testele cerute de plan există și verifică ce spun (confirmat și de review): Challenger mai slab
  nepromovat, Challenger mai bun promovat, o poză din feedback niciodată în test, promovare
  întreruptă la jumătate (o eroare provocată după arhivarea Champion-ului vechi) care lasă
  Champion-ul intact — toate pe SQL Server real, în `FeedbackIntegrationTests`.

### Proba din aplicație (subagenți, prin UI Automation, pe baza de probă)

Pe `LicentaVerify8` (SQL Server Express) și un folder de date de probă, cu un cont de Admin și
unul de Operator și proiectul „Plates” (100 de poze sintetice: 70 OK, 30 cu defect, tipurile
„Scratch” și „Dent”; setul de test: 14 OK + 7 cu defect). `LicentaDb` nu a fost atinsă.

Partea 1 (build-ul de dinaintea celor trei reparații de mai jos):

| # | Ce s-a verificat | Rezultat |
|---|---|---|
| A | Cardul de feedback apare pe un rezultat înregistrat | Trece |
| B | OK | „Thank you. The picture was added to the dataset. Confirmed pictures waiting for re-training: 1 · Threshold: 50.”; rând în `FeedbackItems` (verdictul și versiunea modelului copiate), poză nouă cu `Source = feedback`, `Split = train`, fișierele pe disc; butoanele dispar, rămâne „Confirmed: OK” |
| C | NOK cu Brush-ul rapid | Harta prezisă este deja desenată; după o trăsătură cu mouse-ul și „Save”: adnotare cu 6374 de pixeli, mască 512×512 cu valorile {0, 1}; „Cancel” nu scrie nimic |
| D | NOK fără niciun pixel marcat | Înregistrat ca defect, fără mască |
| E | Copia unei poze de test; aceeași poză de două ori | „…not added to the dataset: it is almost identical to a picture of the test set…” (`Outcome` 3, nicio poză nouă, niciun fișier rămas); a doua oară „…a picture with the same content is already there.” (`Outcome` 2) |
| F | Nicio poză din feedback în afara antrenării | 0 rânduri cu `Source = 'feedback'` și `Split <> 'train'` |
| G | Pragul | „abc”, -1, 10001: „The threshold must be a whole number from 0 to 10000.”, nimic salvat; 5: „Threshold saved: 5.” |
| H | Pornire automată | Două feedback-uri date în timpul unui folder de 900 de poze au atins pragul; nimic nu a pornit cât a rulat inspecția; după ea a pornit singură („A re-training started automatically. Project: Plates · Confirmed pictures: 5 · Threshold: 5.”), cu evaluarea datasetului întâi; cât rulează, antrenarea, „Retrain now”, proiectul și seed-ul sunt blocate, iar o inspecție cerută primește mesajul „placa video este ocupată” |
| I | Decizia | „The Champion (version 1) stays. The Challenger does not classify more test pictures correctly than the Champion. Version 2 remains the Challenger.”; în bază `done` / `kept` / `not_better`, Champion 7/0/0/14, Challenger 7/0/14/0, sumele egale cu setul de test; un singur Champion; cele 5 feedback-uri au `RetrainingId`; regula, verificată de mână, dă același rezultat |
| J | Logul | Niciun `[ERR]`, nicio parolă, token sau hash; două `[WRN]` (placa ocupată) |

Durate (RTX 4060 de laptop, 100 de poze): prima antrenare 20 de minute; re-antrenarea 23 de
minute, din care măsurarea Champion-ului circa 8 secunde; 900 de poze inspectate în 2 minute și
16 secunde.

Găsit de partea 1 și reparat (cu teste noi; văzut reparat în partea 2):

- **Re-antrenarea nu pornea imediat după oprirea inspecției** (pornea la verificarea periodică,
  după 40 de secunde): verificarea de după oprire găsea inspecția încă marcată ca pornită. Era
  urmarea unei reparații de după review (marcajul ținut de pagină); marcajul se încheie acum
  înaintea verificării.
- **Pagina Training rămânea cu date vechi cât rula o re-antrenare pornită automat** (coada
  nescăzută, „No re-training yet”): cardul este citit din nou imediat ce re-antrenarea a fost
  înregistrată.
- **Cu Brush-ul rapid deschis, alegerea altui rând schimba panoul de verdict**, deși desenul și
  cardul rămâneau la primul rezultat: lista este blocată cât Brush-ul este deschis.

Partea 2 (build-ul cu cele trei reparații):

| # | Ce s-a verificat | Rezultat |
|---|---|---|
| K | Reparațiile părții 1 | Lista este blocată cât Brush-ul este deschis; re-antrenarea automată a pornit la mai puțin de o secundă după sfârșitul inspecției; cât rulează, cardul arată coada 0 și re-antrenarea „în lucru” |
| L | Champion schimbat de mână; poze din feedback etichetate greșit, șterse sau corectate din pagina Dataset | Trece; după ștergerea pozei, `FeedbackItems.ImageId` devine NULL, rândul de feedback rămâne |
| M | A doua re-antrenare | `done` / `kept` / `not_better`: Champion-ul (versiunea 2) și Challenger-ul (versiunea 3) au clasificat corect câte 7 din 21 de poze de test; 23 de minute și 15 secunde |
| N | Inspecția după schimbarea Champion-ului | Folosește versiunea curentă, fără repornire; versiunea 1, arhivată, a fost readusă cu „Make champion” |
| O | „Retrain now” | „Cancel” în dialog nu pornește nimic; confirmarea pornește; oprirea: „The re-training was stopped. The Champion stays.”, stare `cancelled`, niciun model nou, serverul ML oprit singur după inactivitate |
| P | Operator | Nu are pagina Training; feedback-ul lui este înregistrat; cu pragul atins nimic nu a pornit (urmărit 111 secunde); după autentificarea unui Admin a pornit singură în circa un minut; cu pragul 0 nu pornește nimic |
| Q | Română, tema întunecată | Textele în română sunt în regulă; în tema întunecată o parte din texte nu se putea citi (mai jos) |
| R | Logul | Niciun `[ERR]`; `[WRN]` doar pentru cele două opriri cerute |
| S | Curățenia | Baza de probă ștearsă, `appsettings.Local.json` și folderul de probă șterse, `git status` curat; `LicentaDb` nu a fost deschisă |

**O promovare nu a fost văzută în aplicație**: în ambele re-antrenări de probă Challenger-ul nu a
fost mai bun (în a doua, din cauza bug-ului de mai jos, care a dus o etichetă greșită în
antrenare). Promovarea este verificată de testele pe SQL Server real și de testele paginii.

Găsit de partea 2 și reparat:

- **Feedback-ul putea ajunge pe altă poză decât cea aleasă** (grav). Cât rula o inspecție pe un
  folder, cardul urma ultimul rezultat afișat, nu rândul selectat: un OK / NOK apăsat pentru rândul
  ales era înregistrat pe poza care tocmai sosise. Regula nouă (`FindFeedbackTarget`,
  `docs/feedback.md`): cât rulează o inspecție, ținta este doar rândul selectat (fără selecție,
  butoanele nu apar); la sfârșitul rulării pagina arată din nou rândul selectat. Trei teste noi
  sau schimbate în `InspectionViewModelFeedbackTests`.
- **Tema întunecată: titlurile paginilor, titlurile de secțiune, etichetele câmpurilor și alte
  texte simple rămâneau aproape negre pe fond închis.** Nu venea din Pasul 8 (era așa de la
  Pasul 2; nicio probă de până acum nu se uitase la tema întunecată pe toate paginile): textul
  care doar își moștenește culoarea nu urmează tema. Cele opt pagini și cele trei stiluri de
  text din `App.xaml` cer acum explicit `TextFillColorPrimaryBrush`.

Partea 3 (build-ul final, pe `LicentaVerify8b`, cu un model nou antrenat în 12 minute și 47 de
secunde), doar pentru aceste două reparații:

| # | Ce s-a verificat | Rezultat |
|---|---|---|
| T | Tema întunecată, toate cele opt pagini (culoarea textului măsurată în captură, pentru fiecare text numit) | Niciun titlu, titlu de secțiune, etichetă sau text simplu nu mai este închis pe fond închis (contrast minim 7:1); în tema luminoasă textele au rămas închise pe fond deschis |
| U1 | Inspecție pe 600 de poze, fără rând selectat | Butoanele OK / NOK lipsesc cât rulează (trei citiri la câte 5 secunde) |
| U2 | Rând selectat în timpul rulării, apoi OK | Cardul a numit rândul ales în toate cele trei citiri, deși pe ecran treceau poze noi; în bază, un singur rând nou, pe inspecția pozei alese |
| U3 | Alt rând, NOK, „Save” fără niciun pixel | Brush-ul se deschide pentru rândul ales, lista este blocată; în bază, rândul este pe inspecția pozei alese, `defect`, fără mască |
| U4 | Sfârșitul rulării cu un rând selectat (150 de poze) | Pagina arată din nou rândul ales (verdictul și scorurile lui, nu ale ultimei poze) |
| U5 | Rulare de 5 poze, nimic selectat | După rulare cardul numește ultima poză; OK ajunge pe inspecția ei |
| U6 | Logul | Niciun `[ERR]`, niciun `[WRN]` |

Observații din partea 3, lăsate așa și trecute la „Rămas de știut”: un rând selectat dispare din
listă după 500 de rezultate; cât rulează o inspecție, zona mare de verdict arată poza cea mai
nouă, nu rândul ales; a doua linie a rândului selectat din lista de poze a paginii Dataset se
citește greu în tema întunecată. Toate cele trei poze confirmate în partea 3 au fost refuzate ca
„aproape identice cu una de test” (poze sintetice din același generator), deci intrarea unei
poze în dataset a fost văzută doar în partea 1.

### Testele „secrete în planuri”: cauza picărilor rare, găsită și reparată

Cele șapte teste care caută token-uri și dovezi de parolă în Query Store și în planurile
păstrate de server picau din când în când în suita completă (la Pasul 8, în trei rulări din
cinci), mereu la verificarea prealabilă „planul procedurii este în memorie”. Până acum cauza era
doar bănuită. Măsurat pe 2026-12-06, din jurnalul de memorie al instanței LocalDB
(`sys.dm_os_ring_buffers`, `RING_BUFFER_RESOURCE_MONITOR`):

- **În timpul suitei, memoria liberă a calculatorului scade de la 7,5 GB la 0,6–1,3 GB**, iar
  serverul SQL primește „memorie puțină” pentru intervale de până la două minute. Cât ține un
  astfel de interval își golește planurile continuu; cele două picări ale unei rulări au căzut
  exact în două asemenea intervale. (Cine consumă cei 6 GB nu a fost măsurat; probabil serverele
  Python pornite de testele ML, care rulează în paralel cu cele SQL.) LocalDB primește semnalul
  și singur, câteva secunde pe minut, chiar cu calculatorul liber.
- **Căutarea se găsea pe ea însăși.** Un plan reține valoarea pe care o aveau parametrii la
  compilare; o căutare compilată cu textul căutat ca parametru (prima, sau oricare după o golire
  a planurilor) își găsea propriul plan. Urmări: verificarea prealabilă „un plan pomenește
  tabelul” era îndeplinită de căutarea însăși, iar o căutare de secret compilată imediat după o
  golire raporta **o scurgere care nu exista** („admin token found”, văzut o dată, la o rulare a
  celor șapte teste). Nicio scurgere reală: secretul apărea doar în planul căutării lui.

Reparat în `Licenta.Tests/Integration/SqlTestDatabase.cs`:

- `SearchPlansAsync` copiază textul căutat într-o variabilă locală (valoarea ei nu ajunge în
  niciun plan) și lasă deoparte planul propriu.
- `SearchPlansPopulatedAsync`, când o încercare nu găsește planul, rulează într-un singur lot o
  instrucțiune care folosește ce numește textul căutat (procedura, cu toți parametrii NULL;
  tabelul; coloana) și caută imediat în planuri (`SearchCacheAtOnceAsync`), fără timp ca planul
  să fie scos între apel și căutare.
- Teste noi, `PlanSearchIntegrationTests` (patru): o căutare nu își găsește propriul plan, nici
  după golirea planurilor (pică pe codul vechi); căutarea într-un singur lot găsește o
  procedură, un tabel și o coloană; un nume inexistent nu rulează și nu găsește nimic.

După reparație: cele șapte teste și cele patru noi, de două ori la rând, apoi suita completă,
fără picări, deși memoria a coborât din nou la 629 MB în timpul ei (37 de semnale de memorie
puțină). **Limită rămasă, de știut:** cât serverul își golește planurile, partea „planuri
păstrate” a unei căutări de secret acoperă puțin (planurile nu mai sunt acolo); dovada care
rămâne este Query Store, care păstrează tot (mod de captură `ALL`).

### Ce au găsit review-urile independente și ce s-a făcut

Două review-uri Opus, pe codul nou (unul: migrarea 009 și depozitul SQL; altul: serviciile,
paginile și jobul Python). Securitate și concurență în bază: nicio constatare. Corectitudinea
măsurătorilor în aplicație: nicio constatare. Reparate:

- **`usp_Retraining_Complete` compara sumele înaintea conflictelor**: un set de test schimbat în
  timpul antrenării răspundea „date invalide” în loc de `test_set_changed`. Sumele se compară
  acum ultimele; testul vechi trimitea numere pe care aplicația nu le trimite niciodată, a fost
  completat cu cazul real.
- **O excepție neașteptată se pierdea la o re-antrenare pornită automat** (nimeni nu aștepta
  rezultatul): pagina o prinde, o scrie în log și afișează eșecul.
- **O re-antrenare automată putea porni în golul dintre apăsarea „Start” și deschiderea sesiunii
  de inspecție** (la cameră, cât se salvează intervalul): pagina Inspection marchează inspecția
  din primul pas.
- **Un tip de defect dezactivat după încărcarea modelului făcea imposibilă salvarea măștii**:
  pixelii lui sunt acum șterși din mască, nu refuzați (o valoare care nu este un tip al
  proiectului este refuzată în continuare).
- Cardul de feedback numește rezultatul care se marchează cât Brush-ul este deschis; mesajul
  „Champion-ul nu a putut fi măsurat” spune toate cauzele; folderele modelelor șterse de bază se
  șterg înaintea citirii deciziei.

Lăsate așa, cu motiv:

- O etichetă de test schimbată și apoi schimbată înapoi între cele două măsurători nu este
  văzută de bază (aceeași amprentă, aceleași sume). Cere două corecturi inverse ale unui Admin
  în timpul unei singure antrenări; scris în contract.
- Rândurile de feedback se păstrează după `FeedbackId` (cele mai noi 10 000), inspecțiile după
  `InspectionId`: o inspecție poate rămâne după ce rândul ei de feedback a fost șters, deci un
  al doilea feedback ar fi acceptat. Din aplicație nu se poate ajunge acolo (feedback-ul se dă
  doar pe rezultatele rulării curente), iar urmarea ar fi doar o poză refuzată ca duplicat.

### Rămas de verificat sau de știut

- **Totul a fost probat pe poze sintetice.** Pe poze reale rămân de văzut: cât de des este
  refuzată o poză ca „aproape identică cu una de test” (pragul de 5 biți) și cât ajută efectiv
  pozele confirmate.
- **Un singur feedback greșit poate strica Challenger-ul pe un dataset mic.** În probă, o poză OK
  confirmată intenționat ca NOK (fără mască) și un defect fără mască au făcut ca modelul nou să
  declare defectă orice poză (pragul de decizie a coborât la 0,025). Regula de promovare a
  păstrat Champion-ul, dar nimic nu avertizează asupra unor astfel de etichete; un Admin le
  corectează din pagina Dataset. De la migrarea 011, cel care a greșit își poate retrage
  feedback-ul din pagina Inspection („Undo”), cât timp poza nu a fost luată de o re-antrenare.
- **Un Champion perfect pe setul de test nu poate fi înlocuit** (Challenger-ul trebuie să
  clasifice corect *mai multe* poze): cu un set de test mic, re-antrenările se încheie cu
  „Champion-ul rămâne”; un Admin poate promova de mână.
- Re-antrenarea automată rulează doar cu un Admin autentificat și fereastra deblocată; cu un
  Operator, o re-antrenare datorată așteaptă.
- Cât rulează o re-antrenare, butonul de pornire a inspecției rămâne activ; inspecția este
  refuzată abia la apăsare, cu mesajul „placa video este ocupată” (ca la antrenare).
- Suita C# completă duce memoria liberă a calculatorului (16 GB) sub 1 GB; testele trec, dar
  nu s-a măsurat cine o consumă (vezi „Testele «secrete în planuri»”).
- Blocarea automată a ferestrei (15 minute) vine și în timpul unei re-antrenări; ea continuă,
  ca o antrenare.
- **Lista paginii Inspection păstrează cele mai noi 500 de rezultate** (`MaxListedResults`).
  Rezolvat pe 2026-12-13: rândul selectat (și cel pentru care este deschis Brush-ul rapid) nu
  mai iese din listă cât este ales; limita se aplică celorlalte rânduri, deci lista are tot cel
  mult 500. Când este deselectat, pleacă la următorul rezultat. Acoperit de teste de view-model,
  nevăzut în interfață.
- Cât rulează o inspecție, zona mare de verdict arată poza cea mai nouă chiar dacă este ales un
  rând sau este deschis Brush-ul rapid pentru el; cardul și Brush-ul arată rândul ales.
- Tema întunecată: a doua linie a rândului selectat din lista de poze a paginii Dataset are
  contrast mic (circa 2:1, text deschis pe albastru deschis). În tema luminoasă, textele
  secundare au circa 3:1 (culoarea temei WPF-UI).

## Ce s-a făcut la Pasul 7

Contractul este în `docs/inspectie.md` (aplicație și bază) și `docs/api.md`, „Inferența (Pasul
7)” (server). Abaterile de la plan sunt trecute în `docs/plan.md`, la Pasul 7.

- **Serverul ML** (`ml/licenta_ml/inference/`): o sesiune de inspecție, cel mult una, cu
  modelul Champion încărcat o dată (`load_bundle`, după compararea hash-urilor) și încălzit;
  predicția refolosește `Bundle.predict`, deci dă exact ce a dat evaluarea de la antrenare.
  Sesiunea și joburile (evaluare, antrenare) se exclud (`409 gpu_busy`); încărcarea are o
  limită de 150 s (`504 load_timeout`). Imaginea vine în cerere (PNG 512×512, verificat din
  antet înainte de decodare) sau ca o cale din folderul de date.
- **Baza** (migrarea 007): tabelul `Inspections`; `usp_Inspection_Projects_List`,
  `usp_Inspection_Champion_Get`, `usp_Inspections_Add` (doar cu modelul Champion, o singură
  înregistrare per cheie de imagine, păstrează cele mai noi 10 000 pe proiect și întoarce
  rândurile scoase), `usp_Inspections_List`; toate cer o sesiune de utilizator activ (Operator
  sau Admin), verificată în procedură. `usp_Projects_SetRoi` refuză acum și când proiectul are
  un model.
- **Aplicația**: `Licenta.Core/Inspection/` (serviciul: copia de lucru 512×512 făcută de
  aplicație, predicția, verificarea răspunsului, fișierele scrise înaintea rândului din bază,
  ștergerea fișierelor inspecțiilor scoase, redeschiderea sesiunii când Champion-ul s-a schimbat
  sau serverul a repornit; istoricul și exportul CSV, cu protecție împotriva formulelor),
  paginile Inspection și History, harta de defecte desenată în WPF (`InspectionOverlay.cs`).
  Camera: previzualizare continuă, cu cadrele vechi aruncate; în istoric intră doar cadrul
  pentru care operatorul apasă „Înregistrează rezultatul”. Un fișier invalid dintr-un folder
  este sărit și numărat; o eroare de disc sau de bază oprește lotul.
- Cât rulează o inspecție, fereastra nu se blochează singură (`IUserActivity.HoldActive`) și
  calculatorul nu intră singur în repaus; sesiunea de pe server există doar cât rulează o
  inspecție. La părăsirea paginii camera se oprește; o rulare pe folder continuă.

### Verificat la Pasul 7 (pe Windows, 2026-12-05)

- Build al soluției: 0 erori, 0 avertismente. `dotnet list package --vulnerable` pe cele trei
  proiecte: nimic.
- Teste C#, cu `LICENTA_TEST_SQL` (LocalDB) și `LICENTA_TEST_ML` setate, pe codul final:
  3883 trecute, 3 sărite (legături simbolice), 0 picate (3886 în total; 3442 la închiderea Pasului 6), deci cu testele de integrare pe SQL și pe serverul ML rulate efectiv. Fără `LICENTA_TEST_ML`, suita a mai rulat de trei ori la rând: 3873 trecute, 0
  picate de fiecare dată.
- Teste Python (cu placa video), pe codul final: 988 trecute, 7 sărite, 0 picate.
- Testele cerute de plan: aceeași ieșire ca la antrenare
  (`test_prediction_equals_bundle_and_training_test_evaluation`, în `ml/tests/test_inference_api.py`,
  și `MlInferenceIntegrationTests` peste granița reală C# – Python); un folder cu fișiere
  invalide nu oprește lotul (`An_empty_file_and_a_file_that_is_not_an_image_are_skipped_with_their_reason`,
  `A_picture_that_was_cut_short_is_skipped_as_damaged`, și proba de mai jos); o singură înregistrare per imagine (`A_file_is_written_before_its_row_and_recorded_once`,
  `Each_image_of_a_folder_is_recorded_once_with_its_own_key`, și în SQL prin cheia unică).
- Drumul de la schema 6 la 7 este acoperit de un test de integrare pe LocalDB.

### Proba din aplicație (subagenți, prin UI Automation, pe baza de probă)

Pe `LicentaVerify7` (SQL Server Express) și un folder de date de probă, cu un cont de Admin și
unul de Operator și proiectul „Plates” (plăci sintetice, tipurile „Scratch” și „Dent”), cu un
Champion antrenat pe placa video. `LicentaDb` nu a fost atinsă (doar citită versiunea: 6). La
sfârșit baza de probă, folderul de date, fișierul local de configurare și fișierul cu parole au
fost șterse (verificat și de sesiune). Primul subagent a rămas fără context înainte de sfârșit;
al doilea a terminat restul. Pentru punctele A–E, G și I primul subagent a raportat doar „trece”,
fără cifre.

| # | Ce s-a verificat | Rezultat |
|---|---|---|
| A | Proiect fără Champion și cu Champion | Trece |
| B | Un singur fișier: verdict și hartă | Trece |
| C | Folder cu 65 de fișiere, dintre care 4 invalide (între ele un fișier gol și o poză trunchiată) | Trece: „Inspected: 61 · With defects: 20 · Skipped: 4”; cele 40 de poze OK și cele 20 cu defect au primit verdictul și tipul așteptat după numele fișierelor; un rând în bază pentru fiecare |
| D | Oprire în mijlocul unui folder de 300 de fișiere | Trece |
| E | Camera laptopului: previzualizare și „Record” | Trece; după „Record” apare „Recorded in the history”, iar rândul este în bază |
| F | Inspecție și antrenare în aceeași fereastră | Se exclud în ambele sensuri (mesajul „ocupat”). În două ferestre ale aplicației nu: fiecare are serverul ei (vezi „Rămas de știut”) |
| G | Blocare automată la 1 minut, cu inspecția pornită | Fereastra nu se blochează cât rulează inspecția |
| H | Contul de Operator | Vede doar Dashboard, Inspection, History, Settings; rulează folderul și camera; rândurile lui din `Inspections` poartă contul lui (61 din folder, 1 din cameră) |
| I | History: filtre, „Load more”, detaliu, fișier lipsă, export CSV, suprascriere | Trece. Anularea unui export nu a putut fi probată (exportul durează sub o secundă); este acoperită de teste |
| J | Română, temă deschisă și întunecată | Textele sunt corecte („Inspecție încheiată. Inspectate: 61 · Cu defect: 20 · Omise: 4.”, „Rânduri exportate: 3.016.”). Găsit și reparat: în filtrul „Rezultat”, „Toate rezultatele” era tăiat (listele lățite de la 150 la 190; văzut reparat în aplicație) |
| K | Memorie | Vezi măsurătorile |
| L | Logurile | Niciun `[ERR]`; nicio parolă, token sau hash. Avertismentele sunt cele așteptate (ocupat, antrenări oprite) |

Măsurători (RTX 4060 de laptop, Champion-ul de probă):

- Deschiderea sesiunii: încărcare 2,7 s, încălzire 0,1 s. O poză: 58 ms pe server, 101 ms în
  total (o citire). Cu modelul minuscul din teste: 38–41 ms pe poză.
- Cameră live 20 de minute (11 citiri la 2 minute): aplicația 272–279 MB memorie privată, fără
  creștere; serverul Python 3,5–3,7 GB memorie rezervată și 1,45–1,7 GB folosită efectiv, fără
  creștere; placa video 1,16–1,45 GiB ocupați în total, față de 0,6 GiB după închiderea
  sesiunii (deci sesiunea ține 0,6–0,85 GiB). La 85 s după „Stop” serverul era oprit.
- Folder (5 minute de rulare continuă): aplicația 189–205 MB, fără creștere.

### Ce a găsit review-ul independent și ce s-a făcut

Toate constatările reale au fost reparate (commit `8b5b74b`):

- Încărcarea modelului nu avea limită de timp: acum 150 s, apoi `504 load_timeout`.
- Zona de interes putea fi schimbată după antrenare (modelul ar fi primit alt decupaj decât la
  antrenare): `usp_Projects_SetRoi` refuză când proiectul are un model.
- O poză păstrată era decodată de WPF fără verificare: `StoredPng.IsWorkSized` (semnătură,
  512×512, 8 biți, mărime) înainte de orice decodare.
- Citirea sursei, scrierea fișierelor și deschiderea fișierului de export rulau pe firul
  apelantului: mutate pe fir de fundal. Progresul exportului este raportat pe firul paginii.
- La cameră, un cadru inutilizabil oprea inspecția: acum este sărit, iar după 30 la rând
  inspecția se încheie cu mesajul despre cameră.
- Redeschiderea sesiunii după schimbarea Champion-ului putea lăsa fișiere fără rând: mutată în
  blocul care face curățenie.
- Texte cu numere corecte și pentru 1; documentele aduse la zi.
- O constatare nu era reală (proiect fără nicio clasă activă: antrenarea îl refuză deja).
- **Teste instabile, vechi**: cele șase teste „secrete în planuri” picau rar, când memoria de
  planuri a instanței era golită sub sarcină. Verificarea lor prealabilă reface acum planurile
  înainte de fiecare reîncercare (`SearchPlansPopulatedAsync`); căutarea secretului rulează tot
  o singură dată.

### Rămas de verificat sau de știut

- **De văzut de utilizator, pe `LicentaDb`** (acum la schema 9): o inspecție pe poze
  reale, cu un model antrenat pe ele; camera folosită pe linie (nu cea a laptopului); o rulare
  live de ore (aici s-au măsurat 20 de minute).
- Două ferestre ale aplicației și antrenarea pornită cât rulează o inspecție: rezolvate la
  completarea pasului (mai jos).
- Antrenarea și evaluarea nu țin fereastra neblocată (doar inspecția o face): fereastra se
  blochează după `AutoLockMinutes`, iar lucrul continuă.
- La cameră, textul de sub rezultat arată „Not recorded” pentru cadrul curent imediat după un
  „Record” (cadrul înregistrat a fost deja înlocuit de următorul); confirmarea este în bara de
  informații.
- History nu are un text cu numărul de rânduri; lista se prelungește cu „Load more”.
- Operatorul vede și exportă inspecțiile tuturor conturilor (confirmat de utilizator).
- Limba este o preferință a contului: alt cont pornește în limba lui.
- Nu s-au putut proba: anularea unui export din interfață, `504 load_timeout` cu un model real
  (doar în teste, cu ceas fals).

## Completarea Pasului 7 (2026-12-05): răspunsurile utilizatorului la întrebările pasului

Utilizatorul a răspuns la cele șase întrebări de la închiderea pasului. Trei au cerut cod:

- **Înregistrare automată la cameră, la un interval ales de utilizator, pe lângă buton.** Pagina
  Inspection are, la sursa „cameră”, câmpul „Automatic recording (s)”: 0 (implicit) înseamnă doar
  cu butonul; 1–3600 înregistrează câte un rezultat de fiecare dată când intervalul a trecut de
  la ultimul rezultat înregistrat (de buton sau automat). Valoarea se alege înainte de pornire și
  rămâne cea aleasă cât utilizatorul este autentificat (nu se păstrează între porniri). O
  înregistrare automată care eșuează din cauza discului sau a bazei oprește inspecția. Rezultatele
  înregistrate de la cameră sunt acum și numărate în linia „OK · Cu defect”.
  (`InspectionViewModel.RunCameraAsync`, `InspectionRules.MaxAutoRecordSeconds`.)
- **O singură copie a aplicației pe calculator.** `Licenta.Core/Ui/SingleInstance.cs` (un obiect
  de sistem cu nume, valabil pentru toate conturile Windows); a doua copie afișează un mesaj și
  se închide. `Ui:AllowMultipleInstances` (implicit `false`) o permite pentru probe cu două
  ferestre. Limită acceptată și documentată: un alt cont Windows care ține aplicația pornită o
  blochează pentru ceilalți.
- **O antrenare cerută cât rulează o inspecție este refuzată înainte de a crea rularea.**
  `InspectionActivity` este marcat de `InspectionService.OpenAsync` cât există o sesiune;
  `TrainingService` întreabă chiar înainte de a înregistra rularea (`TrainingStatus.InspectionRunning`,
  mesaj propriu). Refuzul serverului (`409 gpu_busy`) rămâne pentru o inspecție deschisă exact
  între întrebare și pornirea jobului.

Celelalte trei rămân cum erau (trecute la „Decizii luate”): 10 000 de inspecții pe proiect,
Operatorul vede și exportă tot istoricul, zona de interes blocată după primul model.

### Verificat la completare (pe Windows, 2026-12-05)

- Build al soluției: 0 erori, 0 avertismente. Niciun pachet nou.
- Teste C#, cu `LICENTA_TEST_SQL` (LocalDB) și `LICENTA_TEST_ML`, pe codul final: 3900 trecute,
  3 sărite (legături simbolice), 0 picate (3903 în total; 3886 la închiderea pasului).
- Testele Python nu au fost rulate din nou: niciun fișier din `ml/` nu s-a schimbat.
- Review independent: nimic important; observațiile mărunte reale au fost aplicate (butonul
  repornește intervalul, un mesaj vechi de eroare dispare la următoarea înregistrare reușită,
  textul celei de-a doua copii pomenește și alt cont Windows, teste care nu mai depind de o
  pauză fixă).

### Proba din aplicație (subagent, prin UI Automation, pe baza de probă)

Pe `LicentaVerify7b` (schema 7), cu 202 poze sintetice (150 OK, 52 cu defect; 40 în setul de
test) și un Champion antrenat pe placa video în 36 de minute (pe test: 40 din 40, interval de
95% 91,2–100%). `LicentaDb` nu a fost atinsă; baza de probă, folderul de date, fișierul local de
configurare și parolele au fost șterse (verificat și de sesiune).

| # | Ce s-a verificat | Rezultat |
|---|---|---|
| A | A doua copie a aplicației | Afișează mesajul și se închide; prima fereastră (care antrena) neafectată. Cu `AllowMultipleInstances` pornesc două |
| B | Interval 0, cameră 20 s | Niciun rând în `Inspections` |
| B | Interval 3, cameră 35 s, un „Record” la mijloc | 10 rânduri de cameră; distanțele dintre cele automate: 3,0–3,1 s; lista arată 10 rezultate; nicio eroare |
| B | Câmpul | Ascuns la folder, vizibil la cameră, dezactivat cât rulează; 99999 devine 3600, −5 devine 0; „abc” rămâne scris în câmp (în cod valoarea veche rămâne în vigoare; în probă nu s-a confirmat care a fost folosită); textele în română sunt corecte |
| C | Antrenare cerută în timpul unei rulări pe folder (2 500 de poze) | Mesajul „An inspection is running and uses the graphics card…”; `TrainingRuns` neschimbat (3 → 3); inspecția a continuat; după oprirea ei antrenarea pornește |
| D | Logurile | Niciun `[ERR]`; liniile așteptate pentru a doua copie și pentru refuz |

**Schimbat după probă, verificat doar prin build și teste:** butonul repornește intervalul;
mesajul de eroare vechi dispare; numărarea rezultatelor de la cameră în linia de contoare; textul
celei de-a doua copii („…dacă nu există una, aplicația rulează sub alt cont Windows”).

De știut: la cameră refuzul antrenării se vede rar, pentru că părăsirea paginii Inspection
oprește camera (hotărât la Pasul 7); o rulare pe folder continuă și refuză antrenarea.

## A doua completare a Pasului 7 (2026-12-05): intervalul de înregistrare automată, păstrat pe proiect

Cerut de utilizator („Vreau să fie păstrat pe proiect”), ca răspuns la întrebarea rămasă după
prima completare. Până acum intervalul trăia doar în pagină și pornea de la 0 la fiecare
autentificare.

- **Migrarea `008_inspection_auto_record.sql`** (schema 8): coloana `Projects.AutoRecordSeconds`
  (0–3600, implicit 0; proiectele existente primesc 0, adică exact ce făcea aplicația înainte),
  `usp_Inspection_Projects_List` rescrisă cu coloana în plus, procedura nouă
  `usp_Inspection_AutoRecord_Set` (stări: 1 fără sesiune, 2 valoare în afara limitelor, 3 proiect
  inexistent sau arhivat). `SchemaInfo.ExpectedVersion` este 8.
- **Cine îl poate schimba: orice utilizator activ, Admin sau Operator** (cel care inspectează).
  Este singura coloană din `Projects` pe care o poate schimba un Operator, doar prin procedura
  care verifică sesiunea și limitele. Nu atinge `UpdatedAt`, ștampila datasetului sau modelele.
- **Pagina Inspection:** la alegerea unui proiect câmpul arată valoarea păstrată a proiectului;
  la pornirea unei inspecții cu camera valoarea din câmp este scrisă întâi în bază (de fiecare
  dată, ca inspecția să ruleze sigur cu valoarea proiectului; ultima pornire câștigă), apoi se
  deschide sesiunea și rularea folosește exact valoarea scrisă. Dacă scrierea eșuează, inspecția
  nu pornește și pagina arată motivul. O inspecție pe folder nu scrie nimic. O valoare tastată și
  nescrisă rămâne în câmp cât proiectul rămâne ales, și după recitirea listei.
- Textul de ajutor al câmpului spune acum că valoarea se păstrează pe proiect (en + ro).
- `docs/inspectie.md` (secțiunea „Migrarea 008” și pagina), `docs/plan.md`, `db/README.md` și
  harta sunt la zi.

### Verificat (pe Windows, 2026-12-05)

- Build al soluției: 0 erori, 0 avertismente. Niciun pachet nou; niciun pachet vulnerabil.
- Teste C#, cu `LICENTA_TEST_SQL` (LocalDB) și `LICENTA_TEST_ML`, pe codul final: 3924 trecute,
  3 sărite (legături simbolice), 0 picate (3927 în total; 3903 la prima completare). Testele noi
  pe SQL Server real: fiecare stare a procedurii noi, ca Operator și ca Admin; ordinea
  verificărilor; constrângerea tabelului; token-ul nu ajunge în planuri; procedura în cursa de
  blocaje a inspecției; drumul 7 → 8 pe o bază cu date (și refuzul lui 008 înainte de 007);
  serviciul aplicației, cu sesiunea unui login real, scrie ce citește următorul utilizator.
- Testele Python nu au fost rulate: niciun fișier din `ml/` nu s-a schimbat.
- Review independent (Opus, pe diff): migrarea, blocajele și autorizarea sunt în regulă. O
  constatare reală, reparată: valoarea se scria doar când diferea de cea din listă, deci cu o
  listă veche inspecția putea rula cu altă valoare decât cea din bază; acum se scrie la fiecare
  pornire a camerei și rularea folosește valoarea scrisă. Adăugate și testele cerute (golirea
  selecției de către pagină la recitirea listei, sesiune încheiată la scriere, Stop în timpul
  scrierii, 008 refuzat înainte de 007).
- **Reparat în trecere:** testul `Session_and_lease_tokens_used_by_the_training_procedures_…`
  pica atunci când planul lui `usp_TrainingRuns_Heartbeat` fusese scos din memorie: reluarea
  apelului (adăugată la prima completare) cerea parametri pe care trusa de test nu îi are pentru
  Heartbeat. Reluarea își construiește acum singură parametrii. Ramura rulează doar când planul
  lipsește, deci a fost văzută o singură dată; reparația nu a putut fi provocată la cerere.

### Ce NU s-a verificat

- **Pagina nu a fost pornită din nou după această schimbare** (o probă cere un Champion antrenat,
  36 de minute pe placa video la proba precedentă). XAML-ul nu s-a schimbat în afară de textul de
  ajutor; comportamentul paginii este acoperit de testele modelului de pagină, iar scrierea și
  citirea de testele pe SQL Server. **De văzut de utilizator:** la sursa „cameră” se pune un
  interval, Start, Stop; după ieșirea din cont și o nouă autentificare (sau cu alt cont), același
  proiect arată intervalul pus, iar alt proiect arată propriul interval.
- De știut: nu se ține minte cine a schimbat ultima dată intervalul; cu 1 secundă, cele 10 000
  de inspecții păstrate pe proiect acoperă mai puțin de trei ore de cameră.

## Ce s-a făcut la Pasul 6

Branch `pas-6-antrenare-initiala`, adus în `master`. Lucrat într-o sesiune pornită direct pe
calculatorul utilizatorului (Windows), în clona de pe Desktop, deci și verificat acolo, cu
placa video. Contractul pasului este `docs/antrenare.md` (modelele, antrenarea, raportul, baza
de date, ce face aplicația) și `docs/api.md`, „Tipul `training`”; abaterile de la plan sunt
trecute în `docs/plan.md`, la Pasul 6.

- **Ce face** — Admin-ul deschide pagina Training, alege proiectul și apasă „Start training”.
  Aplicația verifică poarta (evaluare actuală, care nu este roșie), citește datasetul din bază,
  înregistrează rularea, trimite jobul serverului ML, urmărește progresul, verifică raportul și
  fișierele primite și înregistrează modelul. Pagina arată etapa, progresul, timpul scurs,
  butonul de oprire, lista modelelor, raportul modelului ales și istoricul rulărilor.
- **Modelele** (`ml/licenta_ml/models/`), toate cu definiția rețelei scrisă în proiect:
  - *PatchCore* (`patchcore.py`) — peste backbone-ul WideResNet50-2 de la Pasul 5, doar pe poze
    OK; banca de petice este redusă prin selecție „coreset”.
  - *SegFormer* (`mit.py`, `segformer.py`) — encoder MiT-B0, 3,72 milioane de parametri.
  - *U-Net++* (`resnet.py`, `unetpp.py`) — encoder ResNet-34, 25,77 milioane de parametri.
  - *Meta-modelul* (`training/meta.py`) — regresie logistică regularizată, scrisă cu NumPy,
    peste scorul PatchCore și, pentru fiecare rețea de segmentare, probabilitatea maximă și aria
    (în total și pe fiecare tip activ). Decide OK / DEFECT; tipul vine din segmentare.
- **Antrenarea** (`ml/licenta_ml/training/`) — modelele se antrenează pe rând, cu precizie
  mixtă, oprire timpurie, seed fix, anulare și progres. Întâi 5 părți de validare încrucișată
  pentru fiecare model (predicții out-of-fold), din care se antrenează meta-modelul și se alege
  pragul pentru rata de defecte ratate cerută; apoi fiecare model este antrenat pe toată partea
  de antrenare (rețelele de segmentare țin și aici deoparte o bucată de validare și păstrează cea
  mai bună epocă; oprirea timpurie nu oprește o rețea a cărei pierdere de validare încă
  scade); la sfârșit, **o singură evaluare pe setul fix de test**. Serverul refuză un job
  în care o poză de test ar ajunge la antrenare, iar codul de antrenare nu primește deloc pozele
  de test până la evaluarea finală (există test explicit pentru asta).
- **Raportul** — matricea de confuzie, acuratețea, rata de defecte ratate și de rebuturi false,
  fiecare cu interval de încredere Clopper–Pearson de 95%, AUROC, rezultatele pe fiecare tip de
  defect (detectat, tip corect, IoU), lista pozelor de test greșite și rezultatele validării.
  Aplicația recalculează acuratețea și intervalele din matricea de confuzie păstrată în bază.
  **„Ținta este atinsă” apare doar când limita de jos a intervalului acurateței ajunge la
  ținta proiectului**; altfel pagina spune acuratețea măsurată și de ce nu ajunge (de exemplu:
  pentru ținta de 99% sunt necesare cel puțin 368 de poze de test, toate clasificate corect;
  36 pentru 90%, 72 pentru 95%, 736 pentru 99,5%, 3688 pentru 99,9%).
- **Fișierele unui model** — `projects/<cheie proiect>/models/<cheie model>/` cu
  `patchcore.safetensors`, `segformer.safetensors`, `unetpp.safetensors` și `meta.json`
  (coeficienți, standardizare, prag, tipuri). Nimic pickle. La încărcare se verifică SHA-256 și
  descrierea arhitecturii. Baza păstrează cheia, SHA-256 și mărimea fiecărui fișier, nu căi.
- **Baza de date** — migrarea `005_training.sql`: tabelele `TrainingRuns` și `Models` și 7
  proceduri (`usp_TrainingRuns_Start`, `_Finish`, `_Complete`, `_List`, `usp_Models_List`,
  `_Get`, `_SetChampion`). `SchemaInfo.ExpectedVersion` este 5. Baza impune ea: poarta
  antrenării (evaluarea cea mai nouă are ștampila curentă și nu este roșie), o singură rulare
  activă pe proiect, potrivirea matricei de confuzie cu mărimea setului de test numărată de ea
  la pornire, un singur Champion pe proiect. Primul model reușit al unui proiect devine
  Champion; următoarele devin Challenger și pot fi făcute Champion doar explicit, de un Admin.
  Se păstrează cele mai noi 50 de rulări pe proiect și, pe lângă Champion și Challenger, cele
  mai noi 3 modele arhivate; cheile modelelor șterse sunt întoarse, iar aplicația le șterge
  folderele.
- **Ponderi preantrenate** — două fișiere noi, descărcate de `ml\setup.ps1` de la o revizie
  fixată și verificate prin SHA-256: `mit_b0.in1k.safetensors` (14,3 MB) și
  `resnet34.a1_in1k.safetensors` (87,3 MB). Fără ele antrenarea este refuzată cu un mesaj clar.
- **Pachete** — niciun pachet nou, nici în C#, nici în Python. Versiunea `licenta_ml` este 0.6.0.
- **Teste** — C#: 3331 în total (3025 la sfârșitul Pasului 5), cu teste de integrare noi
  pe SQL Server real (migrarea, procedurile, curse între apeluri, interblocări) și două care
  rulează o antrenare mică pe serverul Python real. Python: 899 (535 la sfârșitul
  Pasului 5), pe imagini sintetice mici: fiecare model face un pas de antrenare și unul de
  inferență, salvarea și reîncărcarea dau aceleași predicții, nicio poză de test nu ajunge în
  antrenare.

Cum s-a lucrat: contractul (`docs/antrenare.md`, `docs/api.md`) a fost scris de sesiunea
principală, apoi munca a fost împărțită la subagenți pe fișiere care nu se suprapun: PatchCore
și validarea pe MVTec AD; SegFormer; U-Net++; jobul de antrenare (date, părți, meta-model,
metrici, fișiere); migrarea 005 cu depozitul și testele de integrare; serviciul, view-model-ul,
pagina și testele din aplicație. Sesiunea principală a citit tot codul produs, a scris testul
peste granița reală dintre aplicație și server și a făcut reparațiile. Au urmat două review-uri
independente (Python; SQL și C#), o probă în aplicația pornită pe o bază de probă și un al
doilea review, doar asupra reparațiilor. Proba din aplicație a scos la iveală un defect al
antrenării (modelul final U-Net++), reparat și verificat cu încă o antrenare completă.

### Verificat la Pasul 6 (pe Windows, 2026-12-04 și 05)

- Build al soluției: 0 erori, 0 avertismente. `dotnet list package --vulnerable` pe cele trei
  proiecte: nimic. `pip-audit` pe `requirements.lock` și `requirements-pip.lock`: nimic
  (`torch 2.15.0+cu132` nu există pe PyPI, deci nu poate fi verificat așa). Fișierele de
  versiuni nu s-au schimbat la acest pas.
- Teste C#: 3328 trecute, 3 sărite (legături simbolice, care cer drepturi de administrator), cu `LICENTA_TEST_SQL` (LocalDB) și `LICENTA_TEST_ML` setate, deci
  cu testele de integrare rulate efectiv.
- Teste Python: 892 trecute, 7 sărite, cu ponderile reale și cu placa video.
- Drumul real al migrării (o bază la schema 4, cu date, adusă la 5) este acoperit de un test de
  integrare pe LocalDB.
- **PatchCore pe MVTec AD** (384 px, AUROC pe imagine; pragul din plan este 0,98):
  `bottle` 1,0000, `metal_nut` 1,0000, `zipper` 0,9987. Setul stă doar local, în afara repo-ului.
- **O antrenare completă pe placa video** (RTX 4060 de laptop, 8 GB), rulată de subagentul care
  a scris jobul, pe 200 de poze sintetice de 512×512 (120 OK și 40 cu defect marcate la
  antrenare, 30 OK și 10 cu defect la test, două tipuri de defecte), 5 părți, cel mult 30 de
  epoci. **Rulată cu prima variantă a modelelor finale** (număr fix de epoci), înlocuită apoi;
  antrenarea de verificare a variantei finale este la „Proba din aplicație”:

| Etapă | Durată |
|---|---|
| Citirea și încărcarea | 7,0 s |
| PatchCore, 5 părți | 65,0 s |
| SegFormer, 5 părți | 378,9 s |
| U-Net++, 5 părți | 568,4 s |
| Meta-modelul | 0,1 s |
| Modelele finale (PatchCore, SegFormer, U-Net++) | 13,4 s, 71,4 s, 108,5 s |
| Evaluarea pe test și salvarea | 4,3 s |
| **Total** | **1216,9 s (circa 20 de minute)** |

  Vârful de VRAM alocat: 3559 MiB; 0 înainte și după job. Fișierele: PatchCore 61,4 MB (19 992
  de petice), SegFormer 14,9 MB, U-Net++ 103,2 MB, `meta.json` 2,9 KB. Pe aceste poze sintetice
  ușoare: AUROC 1,0 la validare; la test 10 defecte găsite din 10 și 30 de poze OK din 30,
  adică acuratețe 100% cu intervalul [91,2%, 100%] — deci **nu** „peste 99%”: 40 de poze de
  test nu pot susține o asemenea afirmație. În acea rulare SegFormer a pornit fără ponderile
  preantrenate (fișierul nu fusese încă descărcat); U-Net++ le avea.
- Rețelele, separat, la lot de 8 cu precizie mixtă: SegFormer-B0 2250 MiB vârf și 37,5 poze/s;
  U-Net++ 3583 MiB și 18,3 poze/s.

### Proba din aplicație (subagent, prin UI Automation, pe baza de probă)

Aplicația reală, pornită pe o bază de probă (`LicentaVerify6`) și pe un folder de date de probă,
ambele șterse la sfârșit; `LicentaDb` și folderul real de date nu au fost atinse. Proiectul de
probă: 202 poze generate de 512×512 (o piesă rotundă pe o placă de metal, cu zgârieturi și
lovituri), 120 OK + 41 cu defect la antrenare, 30 OK + 11 cu defect în setul fix de test.

**Proba mare a rulat pe build-ul de la 23:50 (4 decembrie)**, deci înaintea reparațiilor de după
al treilea review, a schimbărilor din antrenare și a reparațiilor de afișare de mai jos. Pe
build-ul final s-a făcut o a doua probă, mai scurtă, cu o antrenare completă (mai jos).

| Verificare | Rezultat |
|---|---|
| Poarta antrenării: neevaluat, evaluare veche, roșu, galben, verde | Textul corect și butonul de pornire blocat în primele trei; la galben, dialog de confirmare (renunțarea nu pornește nimic); la verde pornește direct |
| Seed sau rată invalidă (text, negativ, prea mare, zecimale în plus, gol) | Mesaj clar, nu pornește nimic |
| Antrenare completă cu valorile implicite | Reușită în 23 de minute; etapele în ordine, progresul nu a dat niciodată înapoi (847 de citiri), timpul scurs corect; cât rulează, pornirea, reîncărcarea, proiectul și seed-ul sunt blocate |
| Ecran blocat în timpul antrenării | Antrenarea a continuat și modelul a fost înregistrat (aplicația a stat blocată 88% din timp); deblocarea și schimbarea paginilor păstrează progresul |
| Raportul afișat față de bază și fișiere | Toate numerele de pe ecran sunt cele din bază și din raport; intervalele Clopper–Pearson, recalculate separat, se potrivesc; folderul modelului are exact cele 4 fișiere, cu mărimile și SHA-256 din bază |
| Oprire în timpul antrenării | Oprită în 0,1 s; „Antrenarea a fost oprită. Niciun model nu a fost înregistrat.”; fără rând de model și fără folder; memoria plăcii video eliberată în 2 s; o antrenare nouă pornește imediat |
| Închiderea ferestrei în timpul antrenării | Aplicația și serverul Python se închid într-o secundă, fără folder de model rămas; după repornire rularea apare „Întreruptă”, iar pornirea următoare o închide ca „Abandonată” |
| Al doilea model și promovarea | Al doilea model devine Challenger, primul rămâne Champion; „Fă-l champion” cere confirmare, apoi schimbă stările pe ecran și în bază |
| Dataset schimbat după antrenare | Modelele primesc nota „Datasetul s-a schimbat după antrenarea acestui model”, poarta devine „evaluare veche” |
| Limba română | Toate textele paginii, cu virgulă zecimală; nicio cheie brută |
| Contul Operator | Nu vede paginile Training, Projects, Dataset, Users |
| Jurnalul aplicației | Doar linii INF și un WRN (oprirea provocată); nicio parolă, niciun token sau hash |
| Serverul Python | Se oprește singur la 60 s după ultima folosire; memoria plăcii video revine la valoarea de repaus |

Măsurat în acea probă: vârf de memorie video 5263 MiB pe toată placa (circa 4,2 GiB pentru
antrenare, în validarea U-Net++); interfața a răspuns la citiri în 0,4 ms (median), cel mult
47 ms. Durata pe etape: validarea PatchCore 58 s, SegFormer 5 min 20 s, U-Net++ 13 min 18 s;
modelele finale 12 s, 76 s, 115 s (cu varianta veche a modelelor finale).

Cele două modele obținute, pe setul de test de 41 de poze:

| | Versiunea 1 (seed 1, 1%) | Versiunea 2 (seed 4, 1,5%) |
|---|---|---|
| Găsite / ratate / rebuturi false / OK corecte | 10 / 1 / 0 / 30 | 11 / 0 / 0 / 30 |
| Acuratețe (interval de 95%) | 97,56% (87,14% – 99,94%) | 100% (91,39% – 100%) |
| AUROC la test: PatchCore / SegFormer / U-Net++ | 1 / 1 / **0,397** | 1 / 1 / 1 |
| AUROC la validare: PatchCore / SegFormer / U-Net++ | 1 / 1 / 0,9478 | 1 / 1 / 1 |
| Epoci finale SegFormer / U-Net++ | 32 / 20 | 39 / 33 |

Pagina a spus corect, pentru ținta de 99%: „neconfirmată: sunt necesare cel puțin 368 de poze
de test”; cu ținta proiectului pusă la 90%, versiunea 2 a primit „ținta este atinsă” (limita de
jos 91,39%).

**Ce a scos la iveală proba: un U-Net++ final „mort”.** La versiunea 1, U-Net++ avea AUROC 0,95
la validare și 0,40 pe test. Verificat de sesiunea principală pe fișierul salvat: rețeaua
finală nu găsea niciun defect, nici pe pozele ei de antrenare (probabilitate maximă de circa 0,6
pe toate pozele, OK sau cu defect; encoderul era sănătos). Măsurătoarea pe test a rămas cinstită
(a arătat exact asta: un defect ratat). Două cauze, găsite pe rând:

1. Rețelele finale se antrenau un număr fix de epoci, fără validare, și rămâneau cu ponderile
   de după ultima epocă; nimic dinaintea setului de test nu putea observa o rețea proastă.
   Acum țin și ele deoparte o bucată de validare și păstrează cea mai bună epocă, la fel ca
   modelele părților.
2. După prima reparație, o antrenare completă de verificare (aceleași poze, seed 1, direct prin
   `run_training`, 26 de minute) a dat 11 defecte găsite din 11 și niciun rebut fals, dar
   U-Net++ final era tot mort (AUROC 0,65 pe test; oprit la epoca 22, cu epoca 12 păstrată).
   Urmărit epocă cu epocă: Dice-ul de validare a stat aproape de zero 27 de epoci, cât
   pierderea scădea continuu, apoi a urcat la 0,79 în trei epoci și la 0,90 la epoca 51.
   **Oprirea timpurie îl oprea cât încă învăța** (răbdarea de 10 epoci era numărată doar pe
   Dice). Acum răbdarea nu curge cât pierderea de validare încă scade. Aceeași regulă se
   aplică și modelelor părților, deci și trăsăturile din care învață meta-modelul sunt mai bune.

Regula are un test care pică pe varianta veche (`ml/tests/test_training_pipeline.py`).
Urmarea: antrenarea durează mai mult (U-Net++ merge acum până spre limita de 60 de epoci).

**Proba pe build-ul final** (același subagent, aceeași bază de probă; baza păstra corpurile mai
vechi ale procedurilor din migrarea 005, deci forma finală a procedurilor este verificată doar
de testele de integrare):

| Verificare | Rezultat |
|---|---|
| Listele paginii, în engleză și română, fereastră implicită și maximizată | Nimic tăiat cu „…”; rândul selectat (model sau rulare) are toate liniile lizibile; rândurile neselectate arată ca înainte |
| „Antrenat la / Pornită la <dată>” | Corect în listă, în detaliu și în istoric |
| Blocare și deblocare fără nimic în lucru | Deblocare în 1,2 s, aceeași fereastră, aceeași pagină, același model ales |
| Antrenare completă cu ecranul blocat până la sfârșit (35 de minute), apoi deblocare, **fără „Reîncarcă”** | Mesajul „versiunea 3 a fost înregistrată ca Challenger”, modelul nou în listă și ales, detaliul lui afișat, rularea „Reușită” cu durată în istoric, pornirea din nou permisă, zona de progres dispărută. Nimic nu lipsea. Detaliul urmează modelul ales |
| Fișierele și hash-urile modelului nou față de bază | Identice |
| Jurnalul aplicației | Doar linii INF; nicio parolă, niciun token sau hash |

Cât ecranul este blocat, conținutul paginii nu poate fi citit prin UI Automation, deci starea
paginii a fost citită la deblocare, la 19 secunde după înregistrarea modelului.

Antrenarea de pe build-ul final (seed 1, aceleași poze plus una, deci comparabilă cu versiunea 1):

| | Versiunea 1 (cod vechi) | Versiunea 3 (cod final) |
|---|---|---|
| AUROC la validare: PatchCore / SegFormer / U-Net++ | 1 / 1 / 0,9478 | 1 / 1 / 0,9972 |
| AUROC la test: PatchCore / SegFormer / U-Net++ | 1 / 1 / 0,397 | 1 / 1 / **0,9818** |
| Epoca păstrată SegFormer / U-Net++ | 32 / 20 | 26 / 34 |
| Găsite / ratate / rebuturi false / OK corecte | 10 / 1 / 0 / 30 | 10 / 1 / 0 / 30 |
| Acuratețe (interval de 95%) | 97,56% (87,14% – 99,94%) | 97,56% (87,14% – 99,94%) |
| IoU zgârieturi / lovituri | 0,8503 / 0,9594 | 0,8509 / 0,9632 |
| Durată | 23 de minute | 35 de minute |

U-Net++ este acum o rețea care funcționează. Defectul ratat este aceeași poză în ambele (o
zgârietură, imaginea 341): ansamblul are AUROC 1,0 pe test, deci poza primește o probabilitate
mai mare decât orice poză OK, dar sub pragul ales pe validare pentru „cel mult 1% defecte
ratate” (0,8956). Este exact limita scrisă în `docs/antrenare.md`: garanția ratei de ratări
este a validării; ce se întâmplă cu adevărat spune setul de test, iar 11 poze cu defect în test
dau un interval foarte larg (0,2% – 41%).

Durata pe etape, cod final: validarea PatchCore 57 s, SegFormer 7 min 48 s, U-Net++ 20 min;
modelele finale 10 s, 75 s, 5 min; măsurarea pe test 4 s. Vârf de memorie video: 4878 MiB pe
toată placa (circa 3,9 GiB pentru antrenare).

Defecte de afișare găsite de probă și reparate: liniile secundare ale rândului selectat din
listele paginii erau gri pe albastru, aproape de necitit; textele din istoricul rulărilor erau
tăiate cu „…” (mai ales în română). Acum textele se rup pe mai multe rânduri și rămân lizibile pe
rândul selectat. Textul „antrenarea este blocată: evaluarea este roșie” trimitea la „erorile de
mai jos”, care pe pagina Training nu există; acum spune unde sunt (pagina Dataset, fila
Evaluare). „Antrenat pe / Pornită pe <dată>” a devenit „la <dată>”.

Observații ale probei, nereparate (mărunte; de hotărât dacă se schimbă):

- Schimbarea țintei sau a minimelor proiectului face poarta să spună „datasetul s-a schimbat după
  ultima evaluare” și marchează modelele la fel, deși pozele sunt aceleași (ștampila include
  pragurile; textul induce în eroare).
- Câmpul „defecte ratate acceptate” nu își reface valoarea implicită când ținta proiectului se
  schimbă cât pagina este deschisă; și arată punct zecimal și în română („1.5”).
- Caseta cu ținta folosește ținta de acum a proiectului, nu pe cea de la data antrenării.
- Două cifre diferite pentru aceeași țintă de 99%: avertismentul evaluării cere 300 de poze de
  test, pagina Training spune 368 (cea exactă).
- În jurnal, o oprire apare ca „ended as cancelled (code null)”.
- În română, la mărimea implicită a ferestrei, butonul „Reîncarcă” trece pe al doilea rând în
  timpul antrenării.
- Nevăzute în probă: o antrenare care eșuează (linia roșie din istoric) și caseta „set de test
  prea mic” în română.

### Bug-uri găsite la verificare și reparate

- **U-Net++ putea ieși „mort” fără ca antrenarea să observe** (vezi „Proba din aplicație”):
  rețelele finale se antrenau un număr fix de epoci, fără validare, iar oprirea timpurie oprea
  o rețea care încă învăța. Acum rețelele finale se opresc pe o bucată de validare proprie, iar
  răbdarea opririi nu curge cât pierderea de validare încă scade.
- **O antrenare lungă, lăsată cu ecranul blocat, își pierdea modelul.** Sub blocare aplicația
  nu mai întreabă serverul de sesiune (ca o sesiune părăsită să poată expira), iar după 60 de
  minute fără niciun apel sesiunea expiră; antrenarea terminată după aceea primea „neautorizat”
  la înregistrare și își ștergea fișierele. Acum pagina cere păstrarea sesiunii cât rulează
  antrenarea (`ISessionGuard.KeepSessionAlive`; ecranul rămâne blocat). Rămâne limita de 12 ore
  de la autentificare (vezi „Rămas de știut”).
- Scorurile (AUROC, prag, IoU) erau afișate cu 3 zecimale, deci 0,9995 apărea ca 1,000; acum
  au 4 zecimale.
- Verificarea versiunii motorului în `usp_TrainingRuns_Complete`: pe un text `nvarchar`, un
  tipar `LIKE` cu cratima la sfârșitul listei dă rezultat greșit sub colaționarea binară (o
  versiune validă era respinsă). Valoarea este acum convertită la `varchar`, se verifică prin
  comparație că nu s-a schimbat nimic la conversie (altfel „ă” ar deveni „a” și ar trece), apoi
  se aplică tiparul.
- Fișierele temporare `.partial` scrise de server în folderul unui model erau socotite fișiere
  străine la verificarea folderului.

### Ce au găsit review-urile independente și ce s-a făcut

Primul review, pe codul Python (a verificat intervalele Clopper–Pearson până la 1,7·10⁻¹³ și nu
a găsit nicio cale prin care o poză de test să ajungă la antrenare sau o predicție „din
eșantion” la meta-model):

| Constatare | Rezolvare |
|---|---|
| Pe Windows, lipsa de memorie a calculatorului (nu a plăcii video) apare ca `RuntimeError` cu alt text și era raportată ca eroare internă | Recunoscută după mesaj și raportată ca `out_of_memory`; teste |
| O trăsătură care iese 1,0 la aproape toate pozele (cu un pas de rotunjire mai puțin la câteva) era împărțită la o abatere de 10⁻⁸ și putea hotărî singură verdictul | Vezi al doilea review, care a corectat prima reparație |
| Aceeași mască putea fi trimisă pentru două poze | Refuzată la validarea parametrilor |
| Anulare sosită după salvarea fișierelor: folderul rămâne pe disc | Documentat; aplicația îl șterge (la anulare sau la curățenia de la pornirea următoare) |
| Meta-modelul vede trăsături de la modele antrenate pe 4/5 din date, iar validarea nu este „imbricată” | Limite cunoscute ale metodei, scrise în `docs/antrenare.md`; măsura cinstită rămâne setul de test |
| Fișierul de ponderi preantrenate este verificat, apoi deschis (o fereastră între cele două) | Documentat; fișierul stă în folderul aplicației, al aceluiași cont |

Al doilea review, pe SQL și C# (nimic critic sau grav; a rulat cele 30 de teste de integrare
ale antrenării și a verificat legările din XAML):

| Constatare | Rezolvare |
|---|---|
| Interblocare între proiecte diferite: o pornire parcurgea rulările tuturor proiectelor și bloca un interval de chei din `Models` de care avea nevoie înregistrarea altui proiect (reprodusă: erori 1205) | `FORCESEEK` pe instrucțiunile din tranzacții, verificarea inutilă pe `Models` scoasă; test cu 40 de runde care pica pe varianta veche |
| Foldere de model rămase fără rând în bază (rulare închisă ca eșuată cât serverul încă scria; aplicație oprită între apelul către bază și ștergere) | Curățenie după fiecare pornire: `SweepModelFoldersAsync` |
| `SetChampionAsync`: o eroare la ștergerea folderelor după un răspuns reușit apărea ca eșec; apelul putea fi anulat după trimitere | Rezultatul rămâne reușit, eroarea se loghează; apelul nu se mai anulează odată trimis |
| O pornire presupune că o rulare rămasă `running` nu mai are proprietar | Documentat: antrenarea aceluiași proiect din două aplicații deodată nu este un caz susținut |
| Pagina: reîncărcarea de după antrenare era sărită dacă pagina era ocupată; o eroare la reîmprospătarea istoricului în timpul antrenării ascundea rezultatul; un model ales cât pagina era ocupată nu se mai încărca | Rezultatul antrenării ținut separat de mesajele paginii; reîmprospătarea istoricului nu mai folosește steagul „ocupat”; `WhenIdleAsync`; teste |
| Listele de poze greșite din raport nu erau comparate cu datasetul trimis | Trebuie să fie poze de test cu eticheta corespunzătoare; la fel numărul de poze de test pe tip |
| `@EngineVersion varchar`: un caracter fără formă ASCII devenea asemănătorul lui la conversie | Parametru `nvarchar`, conversie verificată (vezi bug-urile de mai sus); teste |

Al treilea review, doar asupra reparațiilor de mai sus:

| Constatare | Rezolvare |
|---|---|
| Pragul pus la prima reparație pentru „trăsătură aproape constantă” (o miime) anula o trăsătură utilă: un defect rar și mic (arie 0,01 la 2 poze din 300) nu mai era găsit (confirmat numeric) | Pragul coborât la rezoluția float32 (o milionime), plus limitarea valorilor standardizate la ±10 abateri, scrisă în `meta.json`; teste pentru ambele |
| Sub dispecerul WPF, o continuare se reia într-un pas separat: reîncărcarea de după antrenare putea fi tot sărită, dacă un model ales se relua între „pagina este liberă” și pornirea reîncărcării | Sfârșitul antrenării și reîncărcarea pornesc în același pas în care pagina a fost găsită liberă; test cu un context care imită dispecerul, care pică pe varianta veche |
| `FORCESEEK` pe cele două proceduri de listare putea crea o interblocare cu o ștergere din același proiect | Scos de pe listări (citesc în afara tranzacțiilor) |
| Curățenia folderelor citea întâi modelele, apoi folderele | Ordinea inversată: un folder apărut după listare nu mai este judecat; fără foldere, baza nu mai este întrebată |
| Blocarea de interval pe cheia modelului din `_Start` poate ajunge la rânduri ale altui proiect (interblocare teoretică între două porniri care șterg rulări vechi) | Încercată varianta fără blocare; retrasă, fiindcă producea interblocări la porniri cu aceeași cheie. Rămâne documentată; un test nou cu 30 de runde nu a reprodus problema, iar depozitul repetă o dată apelul ales ca victimă |
| Trei teste verificau mai puțin decât spunea numele lor | Întărite |

Reparațiile de după al treilea review, schimbarea modelelor finale și reparațiile de afișare
nu au mai trecut printr-un review independent; sunt acoperite de teste (una și de o verificare
prin stricare intenționată), de antrenarea de verificare și de proba scurtă din aplicație.

### Rămas de verificat sau de știut

- **U-Net++ pornește greu**: pe pozele de probă a stat 27 de epoci cu Dice aproape zero înainte
  să găsească defectele (SegFormer nu are problema). Acum nu mai este oprit înainte, dar
  rețeta lui (rată de învățare, încălzire) merită reglată: ar scurta antrenarea.
- **Pragul ales pe validare nu a ținut rata cerută pe test** în două din cele trei antrenări ale
  probei (1 defect ratat din 11, la „cel mult 1%” cerut). Cu 41 de poze cu defect la validare,
  cea mai mică rată nenulă care se poate observa este 2,4%, deci „1%” nu poate fi garantat de
  validare; raportul spune câte poze au stat la baza alegerii. De urmărit pe poze reale.
- **Metricile pe poze reale.** Tot ce s-a măsurat este pe poze sintetice. Pe pozele
  utilizatorului: durata, memoria și mai ales metricile (și dacă pragul ales pe validare ține
  rata de defecte ratate cerută și pe test).
- ~~O antrenare nu poate depăși durata unei sesiuni (12 ore).~~ Rezolvat la completarea
  pasului: la expirare fereastra se blochează, iar antrenarea continuă (secțiunea următoare).
- **Ținta de 99% cere cel puțin 368 de poze de test**, toate clasificate corect. Cu mai puține,
  pagina arată acuratețea măsurată și spune că setul de test este prea mic pentru țintă.
- Durata crește aproximativ liniar cu numărul de poze marcate cu defect și cu cele 5 părți:
  200 de poze durează 20–30 de minute; câteva mii pot dura ore.
- **Un model antrenat înainte de 2026-12-05 nu mai poate fi încărcat** (`meta.json` are acum și
  limita de ±10 abateri). Nu există astfel de modele în afara bazelor de probă, care au fost
  șterse.
- **Două cifre pentru „câte poze de test cere ținta”**: evaluarea datasetului (Pasul 5)
  folosește regula lui trei (300 pentru 99%), pagina Training intervalul exact (368). Un set de
  300–367 de poze trece de avertismentul evaluării, dar nu poate primi „ținta este atinsă”.
- ~~A doua pornire a aceluiași proiect o abandonează pe prima.~~ Rezolvat la completarea
  pasului: a doua pornire este refuzată cât prima rulează (secțiunea următoare).
- Testul `Admin_and_preference_secrets_never_reach_query_store_or_cached_plans` (Pasul 2) a
  picat o singură dată, într-o rulare făcută în paralel cu alte rulări pe aceeași instanță
  LocalDB, și nu s-a mai repetat (la fel ca testul înrudit notat la Pasul 5).
- Inferența pentru inspecție (Pasul 7) trebuie să folosească `load_bundle` din
  `training/artifacts.py` (verifică SHA-256 și arhitectura) și aceleași trăsături ca la
  antrenare (`training/meta.py`), inclusiv limitarea de ±10 abateri.
- Worktree-urile subagenților acestui pas au fost șterse (erau aduse în branch și curate). A
  rămas unul de la Pasul 5, `.claude/worktrees/agent-a6d9e6c6ea6b2f4ed` (adus în `master`,
  curat), și un branch local neadus nicăieri, `worktree-agent-a273a184f57f657a8`; nu au fost
  atinse.

## Completarea Pasului 6 (2026-12-05): antrenare fără limită de timp, o singură antrenare pe proiect

Făcută după închiderea pasului, în aceeași zi, din răspunsurile utilizatorului la întrebările
raportului: „antrenarea trebuie să ruleze cât are nevoie, nu se oprește niciodată” și „un
proiect se poate antrena doar o singură dată în același timp”. Pe același branch,
`pas-6-antrenare-initiala`, adus din nou în `master`. Contractul este în `docs/antrenare.md`
(„Baza de date (migrările 005 și 006)” și „O antrenare nu este oprită de nicio limită de
timp”) și în `docs/auth.md`; abaterile sunt trecute în `docs/plan.md`, la Pasul 6.

- **O singură antrenare pe proiect** — migrarea `006_training_lease.sql`
  (`SchemaInfo.ExpectedVersion` este 6). Rularea pornită primește un *lease*: aplicația alege 32
  de octeți aleatori, baza păstrează doar SHA-256 (`LeaseHash`) și momentul ultimei reînnoiri
  (`HeartbeatAt`). Aplicația reînnoiește lease-ul la 15 secunde
  (`app.usp_TrainingRuns_Heartbeat`). O rulare `running` reînnoită în ultimele 60 de secunde
  este *vie*: a doua pornire a aceluiași proiect primește starea 7 și mesajul „proiectul este
  antrenat chiar acum din altă fereastră”. O rulare cu lease-ul vechi (aplicația a fost închisă)
  este trecută în `abandoned` de următoarea pornire, ca înainte. Istoricul arată „în curs, în
  altă fereastră” sau „întreruptă”.
- **`_Heartbeat` nu cere sesiune** (singura procedură în afara autentificării): dovada este
  token-ul de lease. Nu poate decât să țină propria rulare neabandonată: schimbă o coloană a
  unui rând existent, nu inserează nimic, nu scrie în jurnal, toate refuzurile sunt aceeași
  stare. Se reînnoiește doar cât **contul care a pornit rularea este încă un Admin activ**
  (găsit de review): altfel aplicația unui cont dezactivat ar putea ține proiectul oricât.
- **Nicio limită de timp nu oprește antrenarea.** Regulile bazei nu s-au schimbat:
  înregistrarea rezultatului cere în continuare o sesiune validă de Admin. Când sesiunea se
  încheie cât rulează o antrenare (cele 12 ore, o sesiune revocată), fereastra **se blochează**
  în loc să treacă la ecranul de login, antrenarea continuă, iar deblocarea este o autentificare
  nouă; modelul terminat între timp așteaptă pe disc și este înregistrat cu sesiunea nouă
  (`ISessionGuard.RenewSessionAsync`, `TrainingService.CloseCallAsync`). Butonul de oprire,
  deconectarea și închiderea ferestrei opresc antrenarea ca înainte.
- **Calculatorul nu intră singur în repaus** cât rulează antrenarea (`ISystemAwake`,
  `Licenta/Services/SystemAwake.cs`: `PowerCreateRequest` / `PowerSetRequest`, „system
  required”). Limitele sunt ale Windows-ului: capacul închis, butonul de pornire și meniul Start
  încheie cererea, iar pe un laptop cu Modern Standby (cum este cel al utilizatorului) **pe
  baterie** cererea este încheiată la 5 minute după timpul de repaus. O antrenare lungă se
  lasă cu laptopul la priză și cu capacul deschis.
- **Două reparații ale migrării 005**, făcute în 006: ștergerea rulărilor vechi din `_Start`
  putea citi rânduri ale altor proiecte și se interbloca între proiecte (acum numește indexul);
  `usp_TrainingRuns_List` putea fi victima unei interblocări cu `_Complete` (acum citește în
  două instrucțiuni: rulările, apoi modelele lor).
- **Texte noi** în ambele limbi: `Lock_SessionEnded`, `Training_Err_AlreadyRunning`,
  `Training_Err_Superseded`, `Training_Run_State_RunningElsewhere`. Mesaje de log noi: 3013
  (fereastră blocată fiindcă sesiunea s-a încheiat), 5054–5060 (lease-ul).
- **Pachete** — niciunul nou.

Cum s-a lucrat: contractul (interfețele din `Licenta.Core`) a fost scris de sesiunea principală,
apoi doi subagenți au lucrat în paralel pe fișiere care nu se suprapun (migrarea 006 cu
depozitul și testele de integrare; serviciul, view-model-urile și testele din aplicație).
Sesiunea principală a citit tot codul, a scris documentația, a cerut un review independent, a
verificat constatările și le-a dat spre reparare, apoi a făcut proba în aplicația reală.

### Verificat la completare (pe Windows, 2026-12-05)

- Build al soluției: 0 erori, 0 avertismente. `dotnet list package --vulnerable` pe cele trei
  proiecte: nimic. Niciun fișier de versiuni nu s-a schimbat.
- Teste C#: 3439 trecute, 3 sărite (legături simbolice), 0 picate, cu `LICENTA_TEST_SQL`
  (LocalDB) și `LICENTA_TEST_ML` setate, deci cu testele de integrare rulate efectiv (3442 în
  total; 3331 la închiderea pasului). Rulată pe ultimul commit de cod.
- Testele Python nu au fost rulate din nou: niciun fișier din `ml/` nu s-a schimbat.
- Drumul real al migrării (o bază la schema 5, cu un model și o rulare lăsată `running`, adusă
  la 6) este acoperit de un test de integrare pe LocalDB.
- Verificări prin mutație ale migrării 006 (făcute de subagent: fiecare condiție scoasă pe
  rând, testele trebuie să pice): toate prinse, în afară de una echivalentă (hash-ul lease-ului
  verificat a doua oară în `UPDATE`).
- `SystemAwake`: cererea chiar ajunge la sistem (starea de execuție a sistemului citită înainte,
  în timpul și după: 0x0 → 0x1 → 0x0). `powercfg /requests` cere drepturi de administrator și
  nu a putut fi citit.

### Proba din aplicație (subagent, prin UI Automation, pe baza de probă)

Pe `LicentaVerify6` (schema 6) și un folder de date de probă, cu două conturi de Admin și
proiectul „Disc” (122 de poze sintetice: 72 OK + 25 cu defect la antrenare, 18 + 7 la test).
`LicentaDb` nu a fost atinsă. La sfârșit baza de probă, folderul de date, fișierul de
configurare local și fișierele cu parole au fost șterse. Capturile și scripturile au rămas în
folderul temporar al sesiunii, nu în repo.

| # | Ce s-a verificat | Rezultat |
|---|---|---|
| A | A doua fereastră, același proiect, cât prima antrenează | Trece. Istoricul arată „În curs, în altă fereastră”, fără zonă de progres; Start dă mesajul „proiectul este antrenat chiar acum din altă fereastră” (en și ro) și nu pornește nimic: un singur rând `running`, `HeartbeatAt` avansează la 15 s, niciun al doilea job. Prima fereastră neafectată |
| B | Fereastra care antrenează, închisă forțat | Trece. Procesele serverului ML dispar în 0,25 s. Start refuzat cât ultima reînnoire are sub 60 s (până la 56 s); la 62 s istoricul arată „Întreruptă”, Start este acceptat (54,7 s de la închidere), rularea veche devine `abandoned`, iar folderul de model rămas de la o rulare veche este șters |
| C | Toate sesiunile revocate în timpul unei antrenări | Trece. Fereastra se blochează (după 14 s și, la a doua încercare, 50 s: sesiunea este verificată o dată pe minut) cu mesajul despre sesiune, nu trece la login; antrenarea continuă 21 de minute sub blocare. După terminarea jobului: rularea rămâne `running`, lease-ul se reînnoiește, fișierele sunt pe disc, niciun rând în `Models`. Parolă greșită: mesajul de eșec împreună cu explicația, fereastra rămâne blocată. Parola bună: rularea devine `succeeded` în 0,54 s, iar pagina arată, fără Refresh, mesajul de succes, modelul nou ales, istoricul și Start activ. Hash-urile și mărimile fișierelor sunt cele din bază |
| D | Contul care a pornit antrenarea este dezactivat (prin SQL) | Antrenarea este oprită la următoarea reînnoire (4,1 s și 9,6 s), placa video se eliberează, niciun proces rămas. Ce vede utilizatorul depinde de ce vine întâi: fereastra trece la login („sesiunea s-a încheiat”) sau rămâne blocată; parola nu mai este acceptată; „Sign out” duce la login. Rularea rămâne `running` cu lease-ul vechi („Întreruptă”) până la următoarea pornire a altui Admin, care este acceptată |
| E | Sesiuni revocate fără nimic în curs | Trece: fereastra trece la login cu mesajul despre sesiune, ca înainte (52,6 s) |
| F | Logurile celor trei ferestre | Nicio eroare; nicio parolă, token, hash sau lease; evenimente noi văzute: 3013, 5056, 5057, 5058 |

Ce a scos la iveală proba și s-a reparat după ea (**texte schimbate după probă, verificate doar
prin build și teste**):

- Mesajul de pe ecranul de blocare spunea „lucrarea în curs nu a fost oprită” și după ce
  antrenarea unui cont dezactivat fusese oprită. Acum spune „Încheierea sesiunii nu oprește o
  lucrare în curs”, adevărat în ambele cazuri.
- Mesajul de log 5056 dădea o cauză falsă („altă pornire a închis rularea”) când reînnoirea
  fusese refuzată din cauza contului. Acum numește ambele cauze.
- Starea „Întreruptă” din istoric pomenește acum și contul care nu mai are dreptul să antreneze.

Ce a rămas așa (mărunte, de știut):

- Când un cont este dezactivat în timpul antrenării lui, mesajul „antrenarea a fost oprită”
  nu ajunge să fie văzut (fereastra trece la login sau rămâne blocată); apare doar în log.
- În a doua fereastră, confirmarea „antrenezi cu avertismente?” este cerută înainte ca pornirea
  să fie refuzată.
- Explicația despre sesiune de pe ecranul de blocare apare în bara roșie de eroare.
- Liniile de log „…refused: the caller is not an administrator (user null)” apar pe drumurile
  așteptate ale unei sesiuni încheiate și par o problemă de drepturi.
- Nu se scrie nimic în log când o pornire abandonează o rulare veche sau îi șterge folderul.
- Nu s-au putut verifica: `powercfg /requests` (cere drepturi de administrator) și repausul
  real; evenimentele 5054, 5055, 5059, 5060 (cer o bază inaccesibilă în timpul antrenării);
  dezactivarea prin pagina Users (s-a făcut prin SQL).
- Prima încercare a probei C a fost întreruptă din afară (aplicația Claude s-a actualizat și a
  închis fereastra pornită din ea): modelul terminat care aștepta deblocarea s-a pierdut, cum
  spune limita de mai jos.

### Ce a găsit review-ul independent și ce s-a făcut

| Constatare | Ce s-a făcut |
|---|---|
| Lease-ul nu avea nicio limită: aplicația unui Admin dezactivat sau retrogradat putea ține proiectul oricât | `_Heartbeat` reînnoiește doar cât contul pornitor este Admin activ; test de integrare cu fiecare caz |
| O stare necunoscută a sesiunii (baza inaccesibilă) era tratată ca „nu”: un model terminat era șters | `RenewSessionAsync` întreabă din nou, în ritmul verificării periodice, până află |
| O excepție din anularea jobului putea ieși din `RunLease` și lua locul rezultatului antrenării | Bucla de reînnoire și `DisposeAsync` nu mai aruncă nimic; mesaj de log 5060 |
| Sesiunea și cererea „fără repaus” erau ținute până la întoarcerea metodei, nu până la sfârșitul antrenării | Eliberate în pasul în care antrenarea s-a terminat |
| Mesajul de pe ecranul de blocare pierdea explicația după o parolă greșită și nu urma limba | `ShowLockMessage` păstrează explicația și o reface la schimbarea limbii |
| `SystemAwake` prindea doar câteva tipuri de excepții | Prinde orice: protecția este „pe cât se poate”, lucrarea continuă |
| Aserțiuni negative bazate pe timp în teste | Făcute deterministe (ceas fals cu numărarea temporizatoarelor) |
| `usp_TrainingRuns_List` victimă a unei interblocări cu `_Complete` (găsit de subagentul SQL) | Lista în două instrucțiuni; test de cursă care pica în 7 din 8 rulări pe varianta veche |

Al doilea review independent, doar asupra reparațiilor, nu a găsit defecte importante. A
confirmat raționamentul blocărilor din antetul migrării 006 și drumurile sesiunii din
`ShellViewModel`. Ce a semnalat:

| Constatare | Ce s-a făcut |
|---|---|
| Trei aserțiuni din `ShellViewModelTests` nu puteau pica (verificau „nu s-a mai întrebat” înainte ca o continuare să fi putut rula) | Se verifică acum și că ceasul fals nu a declanșat niciun temporizator |
| Mesajul compus de pe ecranul de blocare (eșec + explicație) nu este retradus la schimbarea limbii | Lăsat: limba nu se poate schimba cu fereastra blocată |
| Dacă temporizatorul reînnoirii ar arunca altceva decât o anulare, reînnoirile s-ar opri fără a opri jobul (apelul de închidere ar primi atunci 5) | Lăsat: nu are cum să se întâmple în practică; se vede în log (5060) |
| `SystemAwake`: dacă `PowerSetRequest` aruncă după ce `PowerCreateRequest` a reușit, handle-ul este eliberat abia de finalizator | Lăsat |

### Rămas de verificat sau de știut

- **Cât un model terminat așteaptă deblocarea, proiectul rămâne al acelei aplicații**: alt
  Admin nu îl poate antrena până când utilizatorul se autentifică, aplicația este închisă sau
  contul este dezactivat. Nu există o preluare de către alt Admin (utilizatorul a hotărât pe
  2026-12-05 că rămâne așa).
- **Dacă aplicația este închisă cât un model terminat așteaptă deblocarea, modelul se pierde**
  (fișierele sunt șterse la următoarea pornire a unei antrenări).
- **Dacă baza nu poate fi atinsă exact când rezultatul se înregistrează** (`_Complete` se
  termină cu o eroare de conexiune), rezultatul este pierdut: apelul nu se repetă, fiindcă nu se
  știe dacă a fost aplicat (întrebare deschisă).
- O antrenare nu supraviețuiește închiderii aplicației (serverul Python este un proces al ei).
- Repausul pe baterie și capacul închis nu pot fi împiedicate (mai sus). După trezire
  antrenarea continuă; dacă repausul a durat peste un minut și între timp altcineva a pornit
  proiectul, antrenarea este oprită cu mesajul `Training_Err_Superseded`.
- **Rezoluția de lucru** (răspunsul utilizatorului la întrebarea despre defectele mici: „nu am
  de unde să știu, practic aplicația poate antrena orice vrea un utilizator”): modelele lucrează
  la 512×512 pentru orice proiect. Pentru produse cu defecte foarte mici ar trebui ca rezoluția
  să fie o setare a proiectului sau ca imaginea să fie împărțită în bucăți. Utilizatorul a
  hotărât pe 2026-12-05 că rămâne 512×512, cu posibilitatea de a reveni.
- `LicentaDb` a fost adusă la schema 6 pe 2026-12-05 (vezi „Baza reală”).
- Worktree-urile și branch-urile subagenților acestei completări: cele două aduse în branch și curate au fost șterse; au rămas, neatinse,
  worktree-ul de la Pasul 5 (`.claude/worktrees/agent-a6d9e6c6ea6b2f4ed`) și branch-ul local
  `worktree-agent-a273a184f57f657a8`.

## Ce s-a făcut la Pasul 5

Branch `pas-5-evaluare-dataset`, adus în `master`. Lucrat într-o sesiune pornită direct pe
calculatorul utilizatorului (Windows), în clona de pe Desktop, deci și verificat acolo.
Contractul pasului este `docs/evaluare-dataset.md` (ce se verifică, coduri, praguri, scor,
baza de date) și `docs/api.md`, „Tipul `dataset_evaluation`”; abaterile de la plan sunt
trecute în `docs/plan.md`, la Pasul 5.

- **Ce face** — Admin-ul apasă „Evaluate dataset” în fila nouă „Evaluation” a paginii Dataset.
  Aplicația citește datasetul din bază, îl trimite serverului ML (doar chei, etichete și
  numere), primește raportul, îl validează și îl salvează. Patru grupe de verificări:
  - *cantitate:* poze OK, poze pe fiecare tip de defect (numărate din măști), mărimea setului
    de test față de ținta proiectului (regula celor trei), dezechilibru, defecte nemarcate;
  - *calitate:* fișiere necitibile, neclaritate, sub / supraexpunere, rezoluție, aproape-
    duplicate, poze de antrenare aproape identice cu una de test, măști goale / minuscule /
    prea mari / cu tip inactiv;
  - *diversitate:* în spațiul de trăsături al backbone-ului (redundanță, poze neobișnuite,
    test diferit de antrenare);
  - *estimare:* curbă de învățare cu un PatchCore redus, prin validare încrucișată **doar pe
    partea de antrenare**, extrapolată până la ținta proiectului.
- **Verdictul** — o eroare → roșu (antrenarea blocată); doar avertismente → galben (permisă,
  cu avertisment); altfel verde. Scor 0–100, limitat de verdict (49 la roșu, 89 la galben).
- **Texte** — serverul întoarce coduri și numere; frazele („Poze cu defectul «Dent» de adăugat
  și marcat: aproximativ 27”) se compun în aplicație, din resurse, în engleză și română.
- **Pragurile proiectului** — trei valori noi, editabile în formularul de proiect: minimum de
  poze OK (100), minimum de poze pe tip de defect (30), ținta de acuratețe (99%; din ea rezultă
  300 de poze de test).
- **Baza de date** — migrarea `004_dataset_evaluation.sql`: pragurile, tabelul
  `DatasetEvaluations` (cele mai noi 50 pe proiect) și 5 proceduri. `SchemaInfo.ExpectedVersion`
  este 4. O evaluare este legată de starea datasetului printr-o **ștampilă** (SHA-256 calculat
  de bază peste praguri, tipuri de defecte și fiecare imagine cu eticheta, partea și masca ei):
  baza refuză salvarea dacă datasetul s-a schimbat în timpul evaluării, iar orice schimbare
  ulterioară face evaluarea „depășită”. Baza numără ea însăși pozele și refuză un verdict care
  ar permite antrenarea cât timp vede prea puține poze OK.
- **Poarta antrenării** — `TrainingReadiness` (neevaluat / depășit / blocat / permis cu
  avertismente / gata), afișată în fila Evaluation. Blocarea efectivă se face la Pasul 6.
- **Backbone** — WideResNet50-2 cu ponderile publicate de `timm`, cu definiția rețelei scrisă
  în proiect (fără pachetele `timm` și `torchvision`). Fișierul (276 MB) este descărcat de
  `ml\setup.ps1` de la o revizie fixată și verificat prin SHA-256; serverul nu accesează
  rețeaua, iar fără fișier grupele de diversitate și estimare sunt sărite și raportul spune asta.
- **Pachete Python noi** — `numpy` 2.4.6, `pillow` 13.0.0, `safetensors` 0.8.0, fixate cu
  hash-uri în `requirements.lock`. Versiunea `licenta_ml` este 0.5.0.
- **Teste** — C#: 3025 în total (1986 la sfârșitul Pasului 4), din care 24 de integrare noi pe
  SQL Server real și 2 care rulează evaluarea pe serverul Python real. Python: 535 (217 la
  sfârșitul Pasului 3). Fiecare verificare are un test care o declanșează și unul care nu.

Cum s-a lucrat: contractul, tipurile comune și citirea sigură a fișierelor din Python,
serviciul de evaluare, view-model-ul, interfața și textele au fost scrise de sesiunea
principală; un subagent Opus a scris verificările de cantitate și calitate și jobul; altul
backbone-ul, diversitatea și estimarea (cu calibrare pe placa video); altul migrarea 004,
depozitul și testele de integrare (cu două verificări prin stricare intenționată); un subagent
Sonnet testele unitare C# (30 de mutații ale codului, toate prinse de un test); la final, un
review independent făcut de alt subagent Opus. Migrarea SQL și codul Python au fost citite în
întregime de sesiunea principală; testele scrise de subagenți doar în parte. Pentru a verifica
definiția rețelei, subagentul a clasificat cu ea imaginile de fundal livrate cu Windows
(peisaje recunoscute corect); nu a citit alte fișiere ale utilizatorului.

### Verificat la Pasul 5 (pe Windows, 2026-11-30)

- Build al soluției: 0 erori, 0 avertismente. `dotnet list package --vulnerable` pe cele trei
  proiecte: nimic. `pip-audit` pe `requirements.lock` și `requirements-pip.lock`: nimic
  (`torch` cu sufixul `+cu132` nu există pe PyPI, deci nu poate fi verificat așa).
- Teste C#: 3022 trec, 3 sărite (legături simbolice), cu `LICENTA_TEST_SQL` (LocalDB) și
  `LICENTA_TEST_ML` setate, deci cu testele de integrare rulate efectiv. O singură dată, într-o
  rulare a unui subagent făcută în paralel cu alte rulări pe aceeași instanță LocalDB, a picat
  testul din Pasul 4 `Session_tokens_used_by_the_dataset_procedures_never_reach_query_store_or_cached_plans`;
  mesajul nu a fost păstrat, iar în 6 rulări ulterioare nu s-a mai repetat. Dacă reapare,
  mesajul spune dacă a fost o verificare a testului sau un token găsit cu adevărat.
- Teste Python: 529 trec, 6 sărite (5 cer dreptul de a crea legături simbolice; una cere lipsa
  PyTorch), cu ponderile reale și cu placa video.
- Drumul real al migrării (o bază la schema 3, cu date, adusă la 4) a fost verificat pe LocalDB,
  inclusiv cu `db\setup.ps1`. `db\setup.ps1` a creat și o bază nouă pe `localhost\SQLEXPRESS`
  (`LicentaVerify5`), cu toate cele patru migrări; la fel pentru varianta finală a migrării 004.
- Proba din aplicație a fost făcută înaintea ultimei schimbări a procedurii de salvare (regulile
  în plus cerute de review); acea schimbare este verificată doar de testele de integrare.
- Descărcarea reală a ponderilor prin modulul folosit de `setup.ps1`: 275 835 296 de octeți,
  verificați, în 5 s. `ml\setup.ps1` întreg nu a fost rulat din nou.
- Aplicația pornită pe o bază de probă (`LicentaVerify5`) și pe un folder de date de probă
  (`data-verify5`), amândouă șterse la final, condusă prin UI Automation și cu mouse real, pe
  172 de poze sintetice (o piesă rotundă pe o placă metalică; 136 OK, 36 cu defect, 6 „stricate”
  intenționat):

| Verificare | Rezultat |
|---|---|
| Cerințe pentru dataset (pagina Projects) | Valorile implicite 100 / 30 / 99 apar la editare; fiecare valoare invalidă este refuzată cu mesajul ei; 60 / 5 / 90 salvate |
| Fila Evaluation, proiect neevaluat | „This project has not been evaluated yet.” și „Training is blocked: the dataset has not been evaluated.” |
| Prima evaluare (172 de poze, server oprit) | 10,9 s în total, din care pornirea serverului 1,4 s și încărcarea modelului circa 4,7 s; etapele apar pe rând; interfața a răspuns în cel mult 134 ms |
| Raportul | 49 / 100, roșu: prea puține poze cu „Scratch” (5 din 30) și „Dent” (3 din 30); avertismente: set de test 54 din 300 (cu acuratețea care se poate susține, 94,4%), 29 de defecte nemarcate, 4 poze neclare, 2 copii, una prea luminoasă, una prea întunecată, estimare 96,5% sub ținta de 99%; note: o poză de altă mărime, 2 poze neobișnuite |
| Pozele „stricate” plantate | Toate cele 6 găsite: 2 neclare, una întunecată, una luminoasă, copia exactă și copia micșorată |
| „Show pictures” | Lista arată exact pozele constatării (4 neclare; 2 copii; una luminoasă); filtrul devine „From the evaluation” |
| Dataset schimbat după evaluare (o mască salvată) | „Training is blocked: the dataset changed after the last evaluation…” și „The dataset has changed since: evaluate again.” |
| Oprire în timpul evaluării | După 125 ms: „The evaluation was stopped. Nothing was saved.”; evaluarea următoare pornește normal |
| A doua evaluare, cu cerințele coborâte (server pornit) | 4,3 s; 89 / 100, galben; „Training is allowed, with warnings…” |
| Istoric | Două intrări; alegerea celei vechi îi arată raportul, marcat ca depășit |
| În bază | Două rânduri în `DatasetEvaluations`, cu numărul de imagini numărat de bază; doar al doilea are ștampila curentă |
| După repornirea aplicației | Raportul este citit din bază și afișat la fel |
| Română | Fila, etapele, verdictul, constatările, recomandările și istoricul sunt în română; numerele au virgulă zecimală |
| Închiderea aplicației | Procesul iese în 1 s; nu rămâne niciun proces Python |
| Logul | Nicio linie de avertizare sau de eroare de la evaluare |

Măsurători pe placa video (RTX 4060 de laptop), pentru partea cu backbone: 300 de imagini în
8,8 s, cu vârf de 341 MiB de VRAM alocat, revenit la valoarea dinainte după job; 60 de imagini
forțat pe procesor în 12,8 s. Citirea și statisticile unei imagini: circa 13 ms. Căutarea de
aproape-duplicate în cazul cel mai greu (toate pozele cu aceeași amprentă): 1,6 s la 5000 de
poze, 11,5 s la 20000.

### Bug-uri găsite la verificare și reparate

- **Serverul ML rămânea blocat la orice job care încarcă NumPy** (deci și la vechiul „Verifică
  mediul ML”, de când NumPy este instalat). Cauza: firul care urmărește intrarea standard stătea
  într-o citire blocantă pe pipe, iar pe Windows orice altă operație pe același handle așteaptă
  acea citire; biblioteca OpenBLAS din NumPy interoghează handle-urile standard când se
  încarcă. Testele Python treceau (nu porneau un astfel de job pe procesul real); l-au prins
  testele C# cu serverul real. Reparat în `lifecycle.py` (pipe-ul este interogat la 0,25 s cu
  `PeekNamedPipe`), cu test pe procesul real care pică pe varianta veche.
- Căutarea de aproape-duplicate era lentă exact în cazul tipic industrial (cameră fixă, piese
  identice: 39 s la 5000 de poze). Rescrisă cu un produs de matrice pe bloc (de 24 de ori mai
  rapidă), cu decizie exactă pe numere întregi; criteriul a devenit diferența pătratică medie.
- Un refuz al cerințelor pentru dataset era afișat ca „nume invalid” (găsit de subagentul de
  teste). Exemplul din `docs/api.md` contrazicea regula verdictului (la fel).
- Textele de tipul „1 pictures” au fost rescrise („Pictures much brighter than the rest: 1.”).

### Ce a găsit review-ul independent și ce s-a făcut

Review-ul a rulat ambele suite, a atacat procedurile ca un cont cu doar rolul `licenta_app`, a
verificat ordinea blocărilor pentru fiecare procedură din 003 care schimbă datasetul, a dat
serverului fișiere ostile (joncțiuni, PNG pe 16 biți și cu paletă, APNG, „bombe” de 200–300 MB,
tratate în 0 s cu cel mult 2 MB de memorie), a verificat direcția și egalitățile din AUROC, a
încercat adrese păcălitoare pentru descărcarea ponderilor și a oprit forțat părintele unui
server real (serverul a ieșit după 0,39 s). Nimic critic sau grav. Fiecare constatare a fost
verificată în cod înainte de reparație.

| Constatare | Rezolvare |
|---|---|
| **Medie.** În estimare, o poză ținută deoparte își putea găsi copia în banca de memorie (părțile validării încrucișate erau alese pe imagini, nu pe grupuri de aproape-duplicate), ceea ce umfla rezultatul: pe date în care clasele nu se deosebesc, 40 de poze în perechi de copii dădeau AUROC 0,86 în loc de circa 0,5 și făceau să dispară avertismentul „defectele abia se deosebesc” | Aplicația trimite numărul grupului fiecărei imagini (`images[].group`, din `GroupKey`), iar părțile sunt formate din grupuri întregi. Test nou cu exact acest caz. În plus, curba este socotită „în creștere” doar dacă câștigul depășește abaterea dintre părți |
| **Mică spre medie.** O mască salvată la întrebarea „Save the mask?” (la părăsirea unei poze) nu marca evaluarea ca depășită; pagina arăta în continuare „gata” până la următoarea reîmprospătare | Marcată și pe acest drum; două teste noi |
| **Mică.** O țintă scrisă cu virgulă („99,5”) era ignorată în tăcere și se salva valoarea veche; la fel orice text care nu este număr, și în câmpurile zonei de interes de la Pasul 4 | Câmpurile numerice ale formularului de proiect acceptă virgulă sau punct (`NumberText`), iar ce nu este număr dă mesajul de validare. Verificat în aplicație: „92,5” → 925 în bază |
| **Mică.** Scorurile de diversitate și estimare se rotunjeau „la par”, restul „jumătatea în sus” | Aceeași rotunjire peste tot |
| **Mică.** Baza verifica singură doar numărul de poze OK înainte să accepte un verdict galben sau verde | La salvare, baza refuză acum un verdict galben sau verde și când vede ea însăși: niciun tip de defect activ, mai puține poze marcate decât cere un singur tip, poze OK fără niciuna în test, poze cu defect fără niciuna în test. Câte un test pentru fiecare regulă, fiecare verificat prin scoaterea regulii din migrare |

Bănuieli ale review-ului, fără reproducere, lăsate ca limite cunoscute (sunt și în
`docs/evaluare-dataset.md`):

- Banca de memorie a estimării are cel mult 20 000 de petice, cât dau circa 20 de poze; peste
  acest număr curba poate ieși mai plată decât ar fi cu un PatchCore complet. De verificat pe
  date reale înainte de a avea încredere în „mai multe poze nu ajută”.
- Citirea datasetului între două ștampile nu vede o schimbare făcută și anulată de alt Admin
  exact între cele două citiri.

Review-ul nu a încercat: lipsa de memorie pe placa video în timpul unui job, înlocuirea
fișierului de ponderi în timpul rulării, determinismul între două rulări pe GPU, durata
anulării pe procesor. Corecțiile de după review nu au mai trecut printr-un al doilea review
independent; sunt acoperite de testele noi, iar aplicația a fost pornită din nou după ele
(virgula zecimală, o evaluare cu grupuri).

Lăsate așa, cu motiv:

- Pragurile de calitate și de diversitate sunt calibrate doar pe imagini sintetice.
- Regulile relative (neclaritate, expunere) compară pozele între ele: un proiect în care toate
  pozele sunt la fel de neclare nu este semnalat.
- Baza nu poate verifica restul raportului (constatările vin de la serverul ML prin clientul
  unui Admin); verifică doar ce poate număra ea.
- Dacă placa video rămâne fără memorie în timpul evaluării, jobul eșuează („The evaluation
  failed”) în loc să continue pe procesor.
- Descărcarea ponderilor nu folosește un proxy de sistem.
- Estimarea este un model simplificat; nu a fost validată pe MVTec AD (aceea este validarea
  PatchCore-ului complet, la Pasul 6).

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

Observații de la această probă, reparate pe 2026-12-12 (**doar compilate și testate, nevăzute
în aplicație**; de privit la următoarea probă cu camera):

- Numele pozei făcute cu camera folosea ora UTC (`camera-20261130-114413.png` pentru o poză
  făcută la 13:44, ora locală). Acum `DatasetService.ImportFrameAsync` ia ora locală
  (`TimeProvider.GetLocalNow`); test cu trei fusuri orare.
- Rezumatul scria „1 images” pentru o singură imagine. `Dataset_Summary` este acum „Images: {0}
  (…)” / „Imagini: {0} (…)”: numărul nu mai stă lângă substantiv, deci textul este corect
  pentru orice număr în ambele limbi (și pentru „20 de imagini” în română).
- Cu panoul camerei deschis, pe fereastra implicită (1240), coloana editorului rămânea îngustă
  (circa 244 de puncte). Acum, cât camera este deschisă, lista de imagini are 240 în loc de
  320, iar panoul camerei 280 în loc de 340 (previzualizare de 188 înălțime): editorul primește
  circa 384. Butoanele panoului stau într-un `WrapPanel`. Pe o fereastră mai îngustă decât cea
  implicită editorul rămâne tot îngust (cele trei coloane nu au loc); fereastra nu a fost privită.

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
- Worktree-ul rămas de la acest pas (`agent-a273a184f57f657a8`) a fost șters la închiderea
  Pasului 5; branch-ul local `worktree-agent-a273a184f57f657a8` există încă (conținutul lui
  este în `master`; se poate șterge cu `git branch -D`). De la Pasul 5 a rămas un worktree
  blocat de sesiune, `.claude/worktrees/agent-a6d9e6c6ea6b2f4ed`, cu branch-ul lui local, deja
  adus în `master`; se șterge cu `git worktree remove -f -f` și `git branch -D`. Folderul este
  ignorat de git.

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

Pe 2026-12-05, la cererea explicită a utilizatorului („aplică migrările 4 5 6 singur”), sesiunea
a adus-o de la schema 3 la 6 cu `.\db\setup.ps1` (fără `-Reset`). Înainte avea un cont (Admin
activ) și niciun proiect; după migrare are același cont, 41 de proceduri în schema `app` și
tabelele noi goale. Copia de siguranță făcută înainte (schema 3, `COPY_ONLY`):
`C:\Program Files\Microsoft SQL Server\MSSQL17.SQLEXPRESS\MSSQL\Backup\LicentaDb_schema3_20261205.bak`;
se poate șterge după ce aplicația a fost folosită o dată pe baza nouă. Cererea a acoperit doar
aceste migrări, nu și următoarele.

Tot pe 2026-12-05, utilizatorul a cerut: „Adu tu baza de date la zi și fă asta după fiecare
pas”. Sesiunea a adus-o de la schema 6 la 8 cu `.\db\setup.ps1` (migrările 007 și 008, fără
`-Reset`). Înainte: un cont, niciun proiect, 41 de proceduri în schema `app`; după: același
cont, niciun proiect, 46 de proceduri, coloana `Projects.AutoRecordSeconds`, tabelul
`Inspections` gol. Copia de siguranță de dinainte (schema 6, `COPY_ONLY`, verificată cu
`RESTORE VERIFYONLY`):
`C:\Program Files\Microsoft SQL Server\MSSQL17.SQLEXPRESS\MSSQL\Backup\LicentaDb_schema6_20261205.bak`
(folderul nu poate fi citit din sesiune; fișierul se vede prin SQL Server). **Regula de acum
înainte:** după fiecare pas care adaugă o migrare, sesiunea face copia de siguranță și rulează
`.\db\setup.ps1` fără `-Reset`, fără a mai întreba. Aplicația nu a fost pornită de sesiune pe
`LicentaDb`.

Pe 2026-12-06 sesiunea a găsit `LicentaDb` tot la schema 8, deși Pasul 8 (migrarea 009) era
închis și împins: pasul de aducere la zi fusese sărit, iar aplicația ar fi pornit cu mesajul
„schema bazei nu se potrivește”. Adusă la schema 9 cu `.\db\setup.ps1` (fără `-Reset`).
Înainte: un cont, niciun proiect, nicio inspecție, 46 de proceduri, 16 tabele; după: același
cont, niciun proiect, nicio inspecție, 53 de proceduri, 18 tabele. Copia de siguranță de
dinainte (schema 8, `COPY_ONLY`, `CHECKSUM`, verificată cu `RESTORE VERIFYONLY`):
`C:\Program Files\Microsoft SQL Server\MSSQL17.SQLEXPRESS\MSSQL\Backup\LicentaDb_schema8_20261206.bak`.

Pe 2026-12-13 sesiunea a adus `LicentaDb` de la schema 9 la 11 cu `.\db\setup.ps1` (fără
`-Reset`; migrările 010 și 011), după ce schimbările au fost verificate și împinse. Numărul de
rânduri și suma de control a fiecărui tabel cu date (13 tabele: 646 de poze, 263 de adnotări,
2 proiecte, un model, o rulare, 13 inspecții, un cont) sunt identice înainte și după; rularea
veche și-a păstrat rata (10‰), coloana `MaxMissRatePermille` acceptă acum NULL, iar
`FeedbackUndos` este goală. Nicio sesiune nu era deschisă pe bază. Copia de siguranță de
dinainte (schema 9, `COPY_ONLY`, `CHECKSUM`, verificată cu `RESTORE VERIFYONLY`):
`C:\Program Files\Microsoft SQL Server\MSSQL17.SQLEXPRESS\MSSQL\Backup\LicentaDb_schema9_20261213.bak`.

Pe 2026-12-14 sesiunea a adus `LicentaDb` de la schema 11 la 12 cu `.\db\setup.ps1` (fără
`-Reset`; migrarea 012, login păstrat pe calculator), după ce schimbările au fost verificate și
împinse. Numărul de rânduri și suma de control ale fiecăruia dintre cele 19 tabele de dinainte
sunt identice înainte și după (646 de poze, 263 de adnotări, 2 proiecte, 2 modele, 13 inspecții,
2 conturi); s-au adăugat doar tabelul gol `RememberedLogins`, 3 proceduri și rândul de versiune.
Nicio sesiune nu era deschisă. Copia de siguranță de dinainte (schema 11, `COPY_ONLY`,
`CHECKSUM`, verificată cu `RESTORE VERIFYONLY`):
`C:\Program Files\Microsoft SQL Server\MSSQL17.SQLEXPRESS\MSSQL\Backup\LicentaDb_schema11_20261214.bak`.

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
| Verificările datasetului întorc coduri și numere; textele se compun în aplicație | Două limbi, fără text venit de la server; un cod nou este adăugat într-un singur loc pe fiecare parte |
| O evaluare este legată de starea datasetului printr-o ștampilă calculată de bază | Verdictul nu poate fi păstrat pentru alt dataset decât cel evaluat, indiferent de client |
| Baza numără ea însăși imaginile unei evaluări și refuză un verdict care permite antrenarea când vede prea puține poze OK | Restul raportului nu poate fi verificat de bază; ce poate număra, numără |
| Backbone WideResNet50-2 cu ponderile `timm`, definiția rețelei proprie, fără `timm` și `torchvision` (aprobat de utilizator pe 2026-11-30) | Sunt necesare doar straturile până la `layer3`; două dependențe mari mai puțin; ponderile sunt verificate prin SHA-256 și serverul nu accesează rețeaua |
| Estimarea „ajung pozele?” folosește doar partea de antrenare și este afișată ca separabilitate (AUROC), nu ca acuratețe | Setul fix de test nu intră în nimic care seamănă cu antrenarea; acuratețea se măsoară doar pe el, la Pasul 6 |
| Urmărirea intrării standard a serverului ML interoghează pipe-ul, nu îl citește blocant | Pe Windows o citire blocată pe pipe oprește încărcarea bibliotecilor native care se uită la handle-urile standard |
| Testele de integrare pe Windows rulează pe LocalDB | SQL Server Express acceptă implicit doar autentificare Windows; LocalDB acceptă și conturi SQL și nu cere drepturi de administrator |
| SegFormer (MiT-B0) și U-Net++ (ResNet-34) cu definițiile rețelelor scrise în proiect, fără `segmentation_models_pytorch`, `timm` și `torchvision` (decis de utilizator pe 2026-12-04) | Același rezultat, fără trei dependențe mari; ponderile sunt fișiere `safetensors` verificate prin SHA-256 |
| Ponderile MiT-B0 se iau din conversia `safetensors` din depozitul oficial `nvidia/mit-b0` (o cerere de modificare neintegrată, fixată prin commit și SHA-256), comparată tensor cu tensor cu fișierul oficial | Ramura principală are doar un fișier pickle, iar proiectul nu încarcă pickle |
| Meta-modelul este o regresie logistică scrisă cu NumPy, salvată ca numere în `meta.json` | Fără scikit-learn și fără pickle; aceleași trăsături dau aceiași coeficienți |
| Pragul de decizie se alege pe probabilități out-of-fold și la nivelul meta-modelului | Pe probabilitățile „din eșantion” pragul ar ieși prea optimist |
| Rețelele finale de segmentare se aleg ca modelele părților: o bucată de validare ținută deoparte și cea mai bună epocă pe ea (2026-12-05) | Antrenate un număr fix de epoci, fără validare, puteau rămâne într-o stare în care nu găsesc nimic (văzut în proba din aplicație), iar asta se afla abia pe setul de test |
| Răbdarea opririi timpurii nu curge cât pierderea de validare încă scade (2026-12-05) | U-Net++ stă zeci de epoci cu Dice aproape zero înainte să găsească defectele; numărată doar pe Dice, răbdarea îl oprea înainte |
| Rata de defecte ratate cerută este un parametru al fiecărei antrenări, nu o setare a proiectului | Ca setare ar fi schimbat ștampila datasetului fără ca datele să se fi schimbat |
| Primul model reușit devine Champion; următoarele devin Challenger și sunt promovate doar explicit, de un Admin | Promovarea automată, cu regula ei, este a Pasului 8 |
| Baza păstrează pentru un model o cheie, SHA-256 și mărimea fiecărui fișier, nu căi | Aceeași regulă ca la imagini |
| Acuratețea și intervalele afișate se recalculează în aplicație din matricea de confuzie păstrată în bază | Baza poate verifica doar că numerele se potrivesc cu mărimea setului de test; ce se afișează nu depinde de ce a calculat serverul |
| „Ținta este atinsă” se afișează doar când limita de jos a intervalului de 95% ajunge la țintă | Regula proiectului: nu se raportează o acuratețe pe care setul de test nu o susține |
| Sesiunea este ținută în viață cât rulează o antrenare, chiar cu ecranul blocat | Altfel o antrenare mai lungă de o oră își pierdea modelul; ecranul rămâne blocat |
| O antrenare nu este oprită de nicio limită de timp: când sesiunea se încheie, fereastra se blochează, iar rezultatul se înregistrează după o autentificare nouă (cerut de utilizator pe 2026-12-05) | Regulile bazei rămân neschimbate (înregistrarea cere o sesiune validă de Admin); prelungirea sesiunii sau înregistrarea fără sesiune ar fi slăbit autentificarea |
| Un proiect are o singură antrenare vie, ținută printr-un lease reînnoit la 15 secunde și socotit pierdut după 60 (cerut de utilizator pe 2026-12-05) | Baza nu poate ști altfel dacă aplicația care a pornit rularea mai există; o blocare SQL ținută pe o conexiune putea fi luată de orice client al bazei |
| Reînnoirea lease-ului nu cere sesiune, dar cere token-ul de lease și un cont pornitor care este încă Admin activ | O antrenare trăiește mai mult decât sesiunea ei; fără condiția pe cont, un cont dezactivat ar putea ține proiectul oricât |
| Aplicația cere sistemului să nu intre singur în repaus cât rulează o antrenare | O antrenare lungă rulează nesupravegheată; repausul cerut de utilizator nu poate fi împiedicat |
| Rezoluția de lucru rămâne 512×512 pentru orice proiect; pentru defecte mici se folosește zona de interes (decis de utilizator pe 2026-12-05, „cu posibilitatea de a schimba pe viitor”) | Alternativele (rezoluție aleasă pe proiect, împărțirea imaginii în bucăți) sunt schimbări mari; se revine doar dacă pe poze reale defectele nu se văd în copia de lucru din editorul Brush |
| Un proiect al cărui model terminat așteaptă autentificarea celui care l-a pornit nu poate fi preluat de alt Admin (decis de utilizator pe 2026-12-05, „cu posibilitatea de a schimba pe viitor”) | Cu un singur calculator și de obicei un singur Admin situația nu apare; dacă se revine, varianta discutată este un buton „Preia proiectul”, cu confirmare |
| Aplicația face copia de lucru 512×512 și o trimite serverului în cerere, și pentru folder, și pentru cameră | Un singur drum de preprocesare, același ca la dataset; serverul nu citește fișiere din afara folderului de date |
| La cameră: previzualizare continuă; în istoric intră cadrul pentru care operatorul apasă „Înregistrează rezultatul” și, dacă a ales un interval în secunde, câte un cadru la fiecare interval (cerut de utilizator pe 2026-12-05) | Altfel istoricul s-ar umple cu câteva cadre pe secundă ale aceluiași produs |
| Se păstrează cele mai noi 10 000 de inspecții pe proiect; baza le scoate pe cele vechi, aplicația le șterge fișierele (confirmat de utilizator pe 2026-12-05) | Tabelul și discul nu cresc fără limită |
| Pe un calculator rulează o singură copie a aplicației (cerut de utilizator pe 2026-12-05) | Două copii ar porni două servere ML pe aceeași placă video, fără să știe una de alta |
| O antrenare cerută cât rulează o inspecție este refuzată de aplicație înainte de a înregistra rularea (cerut de utilizator pe 2026-12-05) | Refuzul serverului venea după ce rularea era în bază și lăsa o rulare eșuată în istoric |
| Sesiunea de inspecție de pe server există doar cât rulează o inspecție și se exclude cu joburile (evaluare, antrenare) | Placa video are 8 GB; modelele se antrenează pe rând, fără un model de inspecție lângă ele |
| O inspecție în curs ține calculatorul treaz (nu intră singur în repaus). Până pe 2026-12-14 conta și ca activitate pentru blocarea la inactivitate, scoasă atunci împreună cu blocarea manuală | O inspecție live rulează fără tastatură și mouse |
| Inspecția se oprește când sesiunea utilizatorului se încheie | Fiecare inspecție se înregistrează pe contul care o face; fără sesiune nu se poate înregistra |
| Operatorul vede toate proiectele nearhivate și tot istoricul, pe care îl poate și exporta (confirmat de utilizator pe 2026-12-05) | Inspecția este munca Operatorului; istoricul nu conține date ale conturilor în afară de nume |
| Intervalul de înregistrare automată al camerei se păstrează pe proiect, în baza de date, și îl poate schimba orice utilizator activ (cerut de utilizator pe 2026-12-05; rolul este alegerea sesiunii) | Linia unui proiect are ritmul ei, același pentru toți cei care o inspectează; cel care inspectează este de obicei Operatorul |
| Zona de interes nu mai poate fi schimbată după ce proiectul are un model (confirmat de utilizator pe 2026-12-05) | Modelul a învățat pe decupajul de la antrenare; alt decupaj la inspecție ar da rezultate fără legătură cu raportul |
| Inspecția folosește doar modelul Champion; versiunea modelului este scrisă de bază, nu primită de la aplicație | Baza nu are încredere în client |
| Într-o pagină, lucrul care nu trebuie pierdut când pagina este ocupată așteaptă cu `WhenIdleAsync` și pornește în același pas în care pagina a fost găsită liberă | Sub dispecerul WPF fiecare continuare rulează într-un pas separat; între două pași poate porni altceva |
| Re-antrenarea, și cea automată, rulează doar într-o sesiune de Admin, cu fereastra deblocată; cu un Operator autentificat, o re-antrenare datorată așteaptă (hotărât de sesiune la Pasul 8) | Antrenarea este o operație de Admin verificată de bază pe token-ul sesiunii; aplicația nu are un cont al ei |
| Regula de promovare o aplică baza, în `usp_Retraining_Complete`: Challenger-ul devine Champion dacă nu ratează mai multe defecte **și** clasifică corect mai multe poze de test; la egalitate Champion-ul rămâne | „Scorul general” din plan este numărul de poze de test clasificate corect; baza nu are încredere în client, iar schimbarea se face într-o singură tranzacție |
| Champion-ul este măsurat din nou la fiecare re-antrenare, pe setul de test de acum (jobul `model_evaluation`); nu există o acțiune separată „re-evaluează Champion-ul” | Cele două modele se compară pe exact aceleași poze; raportul vechi al Champion-ului poate fi de pe alt set de test |
| Feedback-ul se dă o singură dată pe o inspecție și doar din pagina Inspection, pe rezultatele rulării curente | Baza ține un singur rând pe inspecție; pagina History rămâne doar de citit |
| O poză confirmată intră mereu în partea de antrenare (o scrie baza) și este refuzată dacă este aproape identică cu o poză de test (distanță Hamming ≤ 5) | Setul fix de test nu primește niciodată poze din feedback și nici copii ale pozelor lui în antrenare |
| Pozele în așteptare sunt consumate la pornirea re-antrenării, chiar dacă ea eșuează sau este oprită; ele rămân în dataset | Altfel o re-antrenare care eșuează ar reporni la nesfârșit; următoarea antrenare le folosește oricum |
| Re-antrenarea folosește seed-ul și rata de defecte ratate ale Champion-ului | Cele două modele diferă doar prin date |
| Pașii re-antrenării sunt conduși din C# (`RetrainingService`), nu de serverul Python | Evaluarea, antrenarea și înregistrarea existau deja în C#; serverul primește doar jobul nou de măsurare |
| Se păstrează cele mai noi 10 000 de rânduri de feedback și 50 de re-antrenări pe proiect | Tabelele nu cresc fără limită |
| Pixelii unui tip de defect dezactivat sunt șterși dintr-o mască de feedback; o valoare care nu este un tip al proiectului este refuzată | Un tip dezactivat între încărcarea modelului și salvare nu trebuie să blocheze feedback-ul |
| Cât rulează o inspecție, feedback-ul se dă doar pe rândul selectat în listă | Ce se vede se schimbă cu fiecare poză; un răspuns nu are voie să ajungă pe altă poză decât cea numită pe card |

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
- Proba de interfață din PowerShell: procesul trebuie făcut conștient de DPI (`SetProcessDPIAware`)
  înainte de orice, altfel coordonatele ferestrei și ale mouse-ului nu se potrivesc; fereastra
  se maximizează cu `ShowWindow(…, 3)`. Dialogul de alegere a folderului nu acceptă `ValuePattern`:
  câmpul (id `1152`) se completează cu `WM_SETTEXT`, iar butonul (id `1`) se apasă cu `BM_CLICK`.
  Filele paginii Dataset au id-urile `EditorTab` și `EvaluationTab`; butoanele filei noi:
  `EvaluateButton`, `CancelEvaluationButton`; textele: `ReadinessText`, `ReportScoreText`,
  `ReportVerdictText`, `ReportHeaderText`; listele: `FindingsList`, `GroupLinesList`,
  `EstimateLinesList`, `EvaluationHistoryInput`.
- În Windows PowerShell 5.1, `2>&1` pe `dotnet test` transformă o linie de pe ieșirea de eroare
  într-o eroare și taie restul: ieșirea se trimite într-un fișier cu `>`.
- Suita C# completă, cu integrarea SQL și ML, durează circa 3 minute. Un job blocat pe serverul
  ML o face să dureze peste 10 (fiecare test își așteaptă limita de timp).
- Fișierele de versiuni Python se regenerează cu `pip-tools` 7.7.0 într-un mediu separat
  (comanda este în antetul fiecărui fișier); pentru `requirements.lock` nu se descarcă nimic mare.
- Un subagent pornit în worktree are tot codul, dar nu și `ml\.venv` sau `ml\weights` (ignorate
  de git): subagenții care rulează Python lucrează în clona principală, pe fișiere care nu se
  suprapun, fără comenzi git.
- Un subagent pornit în worktree poate porni de la `master`, nu de la branch-ul pasului: i se
  cere întâi `git merge --ff-only <branch>`.
- Cât aplicația pornită pentru o probă ține fișierele din `Licenta\bin`, restul se construiește
  cu `dotnet build Licenta.Core/Licenta.Core.csproj`, apoi
  `dotnet build Licenta.Tests/Licenta.Tests.csproj -p:BuildProjectReferences=false`, iar testele
  se rulează cu `--no-build`.
- Un test de view-model rulează fără context de sincronizare, deci continuările rulează pe
  loc; ordinea reală din WPF se imită cu `Licenta.Tests/Fakes/DispatcherLikeContext.cs`.
- Setul MVTec AD (trei categorii) stă local, în afara repo-ului; validarea PatchCore se
  rulează cu `python -I -m licenta_ml.tools.validate_patchcore <folder MVTec> <categorie>`, din `ml`.
- Suita Python completă durează circa 4 minute cu placa video; doar fișierele de antrenare,
  circa 2 minute. Suita C# completă, cu SQL și ML, circa 3 minute.
- Pagina Training în UI Automation: `ProjectInput`, `SeedInput`, `MissRateInput`, `StartTrainingButton`, `CancelTrainingButton`, `RefreshTrainingButton`, `TrainingReadinessText`, `TrainingMessageBar`, `TrainingInfoBar`, `TrainingProgressBar`, `TrainingStageText`, `TrainingElapsedText`, `ModelsList`, `ModelTitleText`, `ModelAccuracyText`, `ModelTargetText`, `MakeChampionButton`, `RunsList`. Scripturile probei (PowerShell, UI Automation) nu sunt în repo.
- O fereastră a aplicației pornită din shell-ul sesiunii este închisă odată cu actualizarea
  aplicației Claude (văzut pe 2026-12-05, în mijlocul unei probe lungi). Proba cu două ferestre
  se face adresând fiecare fereastră după identificatorul procesului.
- În Windows PowerShell 5.1, `dotnet test ... *> fișier` (sau `2>&1`) transformă o linie de
  pe stderr în eroare și taie restul; se rulează prin `cmd /c "dotnet test ... > fișier 2>&1"`.
- Șablonul de log nu scrie numărul evenimentului; un eveniment se caută după text. Un log
  deschis de aplicație se citește cu partajare (`FileShare.ReadWrite`).
- Paginile Inspection și History în UI Automation: identificatorul este `x:Name` din XAML
  (`InspectionProjectInput`, `SourceFolderOption`, `SourceCameraOption`, `ChooseFolderButton`,
  `StartInspectionButton`, `StopInspectionButton`, `RecordButton`, `InspectionInfoBar`,
  `InspectionCountersText`, `ResultsList`; `HistoryProjectFilter`, `HistoryVerdictFilter`,
  `HistorySourceFilter`, `RefreshHistoryButton`, `ExportCsvButton`, `HistoryList`, `LoadMoreButton`).
- O probă lungă dată unui singur subagent i-a umplut contextul înainte de curățenie; proba se
  împarte în două, iar curățenia o verifică sesiunea.
- Testul „secrete în planuri” al antrenării a mai picat o dată, cu calculatorul încărcat (o
  antrenare reală în paralel): planul procedurii era scos din memorie înainte de a fi căutat.
  Verificarea prealabilă caută acum imediat după apel și reapelează doar procedura căutată;
  după schimbare, trei rulări complete la rând fără picări (două cu proba din aplicație încă în lucru).
- Proba cu două ferestre ale aplicației cere `"Ui": { "AllowMultipleInstances": true }` în
  `appsettings.Local.json`.
- Importatorul de probă (în folderul temporar al sesiunii, nu în repo) are nevoie de fișierul
  `runtimeconfig` al aplicației lângă el. O antrenare pe 202 poze a durat 36 de minute.
- Suita C# completă se rulează **doar cu calculatorul liber**: ea singură duce memoria liberă
  sub 1 GB, iar în paralel cu suita Python sau cu o probă din aplicație apar expirări SQL fără
  legătură cu codul. Durează 5–9 minute.
- Când un test pe SQL pică „din când în când”, jurnalul de memorie al instanței spune dacă
  serverul era strâmtorat în acel moment: `sqlcmd -I -S "(localdb)\LicentaTest" -E` și
  `sys.dm_os_ring_buffers` cu `ring_buffer_type = 'RING_BUFFER_RESOURCE_MONITOR'` (câmpurile
  `Notification` și `AvailablePhysicalMemory` din XML). Jurnalul de erori al instanței este în
  `%LOCALAPPDATA%\Microsoft\Microsoft SQL Server Local DB\Instances\LicentaTest\error.log`.
- Un subagent de probă care își încheie tura în timp ce așteaptă o antrenare este reluat cu un
  mesaj (`SendMessage`), cu cerința explicită de a aștepta în prim-plan.
- Pagina Inspection în UI Automation, de la Pasul 8: `FeedbackCard`-ul și panoul Brush au
  `x:Name` în `InspectionPage.xaml`; cardul de re-antrenare din Training este `RetrainingCard`.
- Durate la Pasul 8 (RTX 4060 de laptop, 100 de poze sintetice): antrenare 20 de minute,
  re-antrenare 23 de minute, 900 de poze inspectate în 2 minute și 16 secunde.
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
  în original poate dispărea. Soluțiile din plan: zona de interes (există) sau împărțirea
  imaginii în bucăți (nu există). Modelele de la Pasul 6 lucrează tot la 512×512. Răspunsul
  utilizatorului (2026-12-05): nu are de unde ști, aplicația trebuie să meargă pentru orice
  produs. Hotărât apoi în aceeași zi: rămâne 512×512 (vezi „Decizii luate”); întrebarea este
  închisă până când utilizatorul o redeschide.
- **Pragurile verificărilor pe poze reale.** Neclaritatea, expunerea, duplicatele și mai ales
  diversitatea sunt calibrate doar pe imagini sintetice. La prima evaluare a unui dataset real:
  sunt semnalate poze care sunt de fapt în regulă, sau scapă poze evident proaste? Constantele
  sunt în `ml/licenta_ml/dataset_quality/` (`quality.py`, `diversity.py`).
- **Pragul de 30 de poze pe tip de defect și ținta de 99%** dau roșu, respectiv galben, pe
  dataseturi mici. Sunt valorile din plan și se pot schimba pe fiecare proiect; rămân implicite?
- **Licența ponderilor MiT-B0 (SegFormer)** este cea NVIDIA, doar pentru utilizare
  necomercială (potrivită pentru o lucrare de licență; nu și pentru un produs vândut).
  Encoderul ResNet-34 (U-Net++) este Apache-2.0. Rămâne așa, sau se caută alt encoder?
- **Avertisment la pornirea unei antrenări pe baterie** (repausul nu poate fi împiedicat pe
  baterie): se adaugă?
- **Evaluările făcute înainte de 2026-12-13 rămân „la zi” cu cifra veche de poze de test**
  (300 în loc de 368 la 99%) până sunt rulate din nou. Se adaugă regula în ștampila datasetului
  (o migrare), ca să expire singure?
- **Rata de defecte ratate pe test** a depășit rata cerută în două din trei antrenări de probă
  (validarea nu poate garanta 1% cu puține poze cu defect). Se afișează un avertisment anume,
  sau se cere un minim de poze cu defect pentru o rată cerută?
- **Intervalul de înregistrare automată îl poate schimba și un Operator** (hotărât de sesiune,
  nu de utilizator). Rămâne așa, sau doar un Admin îl stabilește?
- **Re-antrenarea automată cere un Admin autentificat** (hotărât de sesiune la Pasul 8). Cu un
  Operator la calculator, o re-antrenare datorată așteaptă până se autentifică un Admin. Rămâne
  așa, sau se caută o cale ca ea să pornească și în tura Operatorului?
- **La egalitate Champion-ul rămâne**, deci un Champion fără greșeli pe setul de test nu poate
  fi înlocuit automat (un Admin îl poate schimba de mână). Rămâne „strict mai bun”, sau la
  egalitate câștigă modelul antrenat pe mai multe date?
- **Un feedback greșit se poate retrage din pagina Inspection** („Undo”, migrarea 011,
  2026-12-13): de către cel care l-a dat sau de un Admin, cât timp poza nu a fost luată de o
  re-antrenare; după aceea, un Admin șterge sau corectează poza din pagina Dataset. Rămâne de
  hotărât dacă pozele confirmate trec pe la un Admin înainte de antrenare.
- **Cât rulează o re-antrenare, „Start inspection” rămâne activ** și refuză abia la apăsare
  („placa video este ocupată”), ca la antrenare. Se dezactivează butonul, cu o explicație?

## Ce urmează: Pasul 9

Specificația completă este în `docs/plan.md`, secțiunea „Pasul 9” (teste cap-coadă, ghid de
instalare, documentația pentru licență). De ținut cont din Pasul 8:

- **O promovare reală nu a fost văzută în aplicație** (doar în testele pe SQL Server și în
  testele paginii): proba cap-coadă de la Pasul 9 ar trebui să ajungă la una, cu un Champion
  antrenat pe puține poze și feedback corect dat pe multe.
- Testele C# care pornesc serverul Python rulează pe rând din 2026-12-13; memoria folosită de
  suita completă nu a fost măsurată din nou.
- Tema întunecată a fost probată abia la Pasul 8; ghidul și capturile de ecran pentru licență
  trebuie să treacă prin toate paginile în ambele teme și în ambele limbi.
- Întrebările deschise de mai sus (re-antrenarea în tura Operatorului, egalitatea, retragerea
  unui feedback) schimbă textul ghidului; de întrebat utilizatorul înainte de a-l scrie.
- Contractul feedback-ului și al re-antrenării este `docs/feedback.md`; abaterile de la plan
  sunt în `docs/plan.md`, la Pasul 8.
