# Konzept: Update-Management

Kontrolliertes Aktualisieren von Stack-/Container-Images — sicher (optionales Backup vorher,
Health-Check nachher, automatischer Rollback), flexibel (manuell mit Bestätigung oder automatisch),
registry-übergreifend (Docker Hub, ghcr.io, private) und mit Versions-Pinning/Override.

Baut auf vorhandenen Bausteinen auf: Registry-v2-API (`RegistryApiClient`), Stacks/Compose-Deploy
(`StackService`/`StackCommands`), Volume-/Bundle-Backup, Schedules und `ContainerRegistry`.

## Stand (Oktober 2026)

| Teil | Stand |
|---|---|
| Erkennung bewegter Tags (lokaler Digest gegen Registry-Digest) | umgesetzt (`UpdateService.CheckStackAsync`) |
| Manuelles Update mit optionalem Bundle-Backup vorher | umgesetzt (Stacks → Update, `/api/v1/stacks/{name}/actions/update`) |
| Badge „Update“ in der Stacks-Liste | umgesetzt (letzte Prüfung im Speicher, `UpdateCheckCache`) |
| Zeitgesteuert: nur prüfen und melden, oder anwenden | umgesetzt (Schedule-Aktion *Update stacks*) |
| Health-Gate (90 s, laufend und gesund) und Rollback: das alte Image bekommt vor dem Pull einen eigenen Tag (`:matdock-rollback-<tag>`) und bei einem Fehler seinen Tag zurück, dann neu deployen | umgesetzt (Update-Seite, Schedule-Aktion; die API wie bisher ohne) |
| Update-Historie je Stack (wer, wann, Ergebnis, welche Services mit welchem Image; die letzten 50) | umgesetzt (`StackUpdateRun`, Update-Seite) |
| Pinning je Service: ein gepinnter Service wird beim `compose pull` ausgelassen (manuell, Schedule, API) und nie als Update gemeldet | umgesetzt (`Stack.PinnedServices`) |
| Hinweis auf eine neuere Versions-Tag (`1.2.3` → `1.3.0`, nur reine Versionen, nur Information) | umgesetzt (`TagVersion`) |
| Eigene Version pro Service (Image-Override): MatDock läuft ein anderes Image als die Compose nennt, die Datei (Git oder Editor) bleibt unverändert; Basis-Prüfung, Backup/Restore | umgesetzt (`Stack.ImageOverridesJson`, `matdock-override.yml`, Update-Seite, `PUT /api/v1/stacks/{name}/images/{service}`) |
| Eigene Update-Regeln (global, je Environment, je Stack; Strategie auch je Service): Modus Aus/Melden/Automatisch, Strategie Tag/Minor/Latest/Pinned, Zeitfenster, Intervall, Backup, Rollback, Meldungen | umgesetzt (`UpdatePolicy`, `/Updates/Rules`) |
| Automatik: prüft je Stack nach seiner Regel, meldet eine neue Version einmal, wendet sie im Automatik-Modus im Zeitfenster an | umgesetzt (`UpdateAutomation`, alle 15 Minuten, `UpdateNotice`) |
| Update-Übersicht über alle Environments mit Prüfen und Update-All, Kennzahl im Dashboard | umgesetzt (`/Updates`) |

## 1. Was heißt „Update"?
- **Bewegtes Tag** (`:latest`, `:stable`): gleicher Tag, **neuer Digest** in der Registry → Image geändert.
- **Neue Version** (gepinnt `:1.2.3`): höheres Tag (`:1.3.0`) existiert → Versionssprung verfügbar.
- Optional **Compose-Update** bei Git-Stacks (neuer Commit) — läuft über *Sync*; Update-Management ergänzt die *Image*-Ebene.

## 2. Update-Erkennung
- Pro Service-Image: **laufenden Digest** (`docker image ls --digests` bzw. `image inspect`) mit dem
  **Registry-Digest** von `repo:tag` vergleichen (`RegistryApiClient.GetDigestAsync` per v2-Manifest-HEAD,
  Bearer-Flow vorhanden).
- Gepinnte Versionen: Tag-Liste (`ListTagsAsync`) + Semver-Vergleich → „neuere Version verfügbar".
- Registry-Auswahl automatisch per Image-Host über vorhandene `ContainerRegistry`-Credentials.
- Ergebnis gecacht → Badge in der UI statt Live-Call pro Aufruf.

## 3. Modi (pro Stack)
- **Manuell + Bestätigung** (Default): Diff (alt→neu) + Optionen (Backup/Rollback) → bestätigen.
- **Automatisch** via **Schedules** (neue Aktion `UpdateStack`, Cron) mit hinterlegten Sicherheitsoptionen.
- **Nur benachrichtigen**: Schedule prüft und meldet über die Notification-Kanäle.

## 4. Ablauf eines Updates (sicher)
1. (optional) **Backup vorher** (Bundle-/Volume-Backup).
2. **Aktuelle Digests merken** (Rollback); alte Images bleiben lokal.
3. **Pull** der neuen Images (mit `docker login`).
4. **Redeploy** (`compose up -d`).
5. **Health-Gate**: alle Services running/healthy und N Sekunden stabil.
6. **Erfolg** → Backup je nach Einstellung behalten/verwerfen.
7. **Fehler / kommt nicht hoch** → **Rollback**.

## 5. Rollback & Backup-Aufbewahrung
- Rollback: Redeploy mit gemerkten **alten Digests** (Override auf `repo@sha256:alt`) — schnell (Images noch lokal).
- Backup behalten (wenn gewünscht) + optionaler Volume-Restore aus dem Pre-Update-Backup.
- Update-Läufe werden protokolliert (was, alt→neu, Ergebnis, Rollback).

## 6. Version pinnen / überschreiben
- **Pinnen**: Service auf festes Tag/Digest → Auto-Update lässt ihn in Ruhe.
- **Override**:
  - Inline-Stacks: Image-Tag direkt im YAML setzen.
  - Git-Stacks (Repo unverändert): generierte **Override-Datei**, Deploy mit `-f compose.yml -f matdock-override.yml`.

## 7. Datenmodell (neu)
- `StackUpdatePolicy` (pro Stack): `Mode`, `PreUpdateBackup`, `RollbackOnFailure`, `KeepBackupOnFailure`,
  `HealthGraceSeconds`, `AutoScheduleCron`/verknüpfter Schedules-Task.
- Pro Service (JSON): `PinnedRef` / `OverrideTag`.
- `UpdateCheckResult`-Cache je Stack/Service; `UpdateRun`-Historie.

## 8. UI / Integration
- Stacks-Liste/-Detail: „Updates"-Badge, *Auf Updates prüfen*, *Update* (Dialog mit Diff + Optionen);
  pro Service Pin-/Override-Control.
- Dashboard: Kennzahl „Updates verfügbar".
- Schedules: *Update anwenden* / *Nur prüfen & melden*.
- Registry: wiederverwendet für Digest/Tag-Abfragen + Login.

## 9. Edge Cases
Multi-Arch (Manifest-Listen-Digest), `build:`-Services (übersprungen), Standalone-Container
(v1 Fokus Stacks), Registry-Rate-Limits (via Credentials), private/insecure Registries.

## 10. Phasenplan
1. **Erkennung + manuelles Update**: Digest-Vergleich (bewegte Tags), Badge, „Update" mit optionalem Pre-Backup.
2. **Health-Gate + Rollback** (alte Digests) + Backup-Aufbewahrung.
3. **Auto-Update via Schedules** (anwenden / nur-melden).
4. **Pinning & Override** (Semver für gepinnte Services, Override-Compose für Git-Stacks).

## 11. Image-Override: das Tag der Compose ist nur der Startwert

MatDock kann pro Service ein anderes Image laufen lassen, als die Compose nennt, ohne die Compose zu ändern (weder im Git noch im Editor).

- **Speicherort:** `Stack.ImageOverridesJson`, je Service `{base, image}`. `base` ist das Image, das die Compose beim Setzen nannte (so geschrieben, mit Variablen), `image` das, das MatDock laufen lässt.
- **Wirkung:** Beim Deploy schreibt MatDock `matdock-override.yml` neben die Compose (nur `services.<name>.image`), alle Compose-Befehle (deploy, update, pull, up, down, start, stop, restart, Git-Sync) nennen sie als zweite `-f`-Datei, wenn sie existiert. Ohne Override wird die Datei entfernt und compose läuft wie früher.
- **Compose wird bearbeitet:** Eine Änderung an anderer Stelle lässt den Override in Ruhe. Ändert sich die Image-Zeile des Services (Basis stimmt nicht mehr) oder verschwindet der Service, gewinnt die Compose: der Override wird verworfen und das gemeldet (Meldung beim Speichern, im Deploy-Ausgang). Halb getippte Dateien (kein gültiges YAML, nur `include:`) kosten keinen Override.
- **Backup/Restore:** Das Bundle-Manifest enthält die Overrides (`ImageOverrides`; null = ältere Bundles, ein Restore lässt dann die aktuellen). Ein Restore stellt nur die wieder her, die zur wiederhergestellten Compose passen.
- **Bedienung:** Stacks → Update (Feld je Service, Zurück-Knopf), Hinweis im Compose-Editor, API `PUT /api/v1/stacks/{name}/images/{service}` (`{image}`, leer = zurück), `imageOverrides` im Stack-Detail.
- **Grenze:** Wer auf dem Host direkt `docker compose up` ohne MatDock ausführt, bekommt den Compose-Stand ohne Override.

## 12. Update-Regeln und Automatik

- **Regeln:** `UpdatePolicy` je Geltungsbereich (global, Environment, Stack). Jeder Wert darf leer sein ("wie die weitere Regel"); für einen Stack gewinnt je Wert die engste Regel, dahinter kommt der eingebaute Standard (Modus Aus, Strategie Tag, alle 6 Stunden, Backup und Rollback an, Meldungen an). Das Zeitfenster (Serverzeit, Start/Ende, über Mitternacht möglich, gleich = ganztägig) gilt als Paar.
- **Strategien:** *Tag* (neuer Digest unter demselben Tag), *Minor* (neueste Version mit derselben ersten Zahl), *Latest* (neueste Version), *Pinned* (nie). Je Service in der Regel des Stacks überschreibbar. Versionen sind Tags aus Zahlen und Punkten (mindestens zwei Zahlen); ein Suffix wie `-alpine` ist eine eigene Reihe: `16.4-alpine` zieht nur zu `16.9-alpine`, nie zu `16.9`.
- **Ablauf der Automatik** (`UpdateAutomation`, Hintergrunddienst alle 15 Minuten): je Stack mit Modus Melden oder Automatisch, höchstens so oft wie das Intervall der Regel, wird geplant (`UpdateService.PlanStackAsync`). Neue Images werden einmal gemeldet (`UpdateNotice`, je Stack, Service und Ziel). Im Automatik-Modus innerhalb des Fensters setzt MatDock für Versionen einen Image-Override (Abschnitt 11) und führt das Update mit Backup und Health-Gate der Regel aus (Verlauf: Auslöser `auto`). Dann wird das Ergebnis gemeldet.
- **Fehlschlag:** Ein Update, das nicht zustande kam (Backup oder Pull fehlgeschlagen) oder zurückgerollt wurde, nimmt seinen Override zurück und wird nicht erneut versucht, bis ein neueres Ziel da ist. Bringt es unhealthy Container ohne Rollback hoch, bleibt der Override (der Stack läuft, was er sagt).
- **Rollback und Override:** Ein Rollback deployt den Stack erneut; damit er das alte Image wirklich bringt, setzt er vorher die Overrides der Services zurück, deren Image-Referenz das Update geändert hat.
- **Bedienung:** `/Updates` (Übersicht, Prüfen, Update-All, Regel je Stack), `/Updates/Rules?scope=Global|Environment|Stack` (nur Administratoren), Kennzahl "Updates available" im Dashboard. Der Stand der letzten Prüfung liegt nur im Speicher (`UpdateCheckCache`).

## 13. Host-Updates: Docker Engine und Systempakete (apt)

Neben den Images der Stacks zeigt die Updates-Seite die **Hosts** der Umgebungen: welche Docker-Version läuft, auf welche apt sie heben
würde, wie viele Systempakete ausstehen (davon Sicherheits-Updates), wie alt die Paketlisten sind und ob der Host auf einen Neustart wartet.

- **Wie MatDock auf den Host schaut:** über einen kurzlebigen Hilfs-Container (`HelperImage`, busybox) auf der Docker der Umgebung, der per
  `chroot` die apt des Hosts fragt (`apt-get -s dist-upgrade`, nichts wird installiert). Das Root-Dateisystem des Hosts ist dabei nur lesend
  eingehängt, beschreibbar sind nur die Paketlisten, apts Cache und ein tmpfs für `/tmp`. So geht es bei einer **Local**-Umgebung (MatDock
  selbst im Container) genauso wie über SSH, und es braucht kein sudo-Passwort.
- **Paketlisten:** jede Prüfung frischt sie vorher auf (`apt-get update`, Netz des Hosts). Listen älter als zwei Tage werden markiert –
  sonst wäre „keine Updates“ nur geraten (so war es auf ve-docker-2: Listen von August, in Wahrheit Dutzende ausstehende Updates).
- **Automatisch:** `HostUpdateMonitor` schaut alle sechs Stunden auf alle Hosts (drei Minuten nach dem Start zum ersten Mal) und
  benachrichtigt einmal, wenn eine Umgebung eine neue Docker-Version oder Sicherheits-Updates bekommt. „Check all“ auf der Updates-Seite
  prüft Stacks und Hosts zusammen; das Dashboard nennt die Hosts mit Docker- oder Sicherheits-Updates.
- **Docker aktualisieren:** der Knopf je Host hebt nur die Docker-Pakete (Engine, CLI, containerd, Plugins) mit
  `apt-get install --only-upgrade` (Konfigdateien bleiben, nichts fragt nach). Der Hilfs-Container übergibt das an systemd auf dem Host
  (`nsenter` + `systemd-run`, eigene Einheit `matdock-host-update-<hex>`), damit es zu Ende läuft, auch wenn Docker dabei neu startet.
  Log und Exit-Code landen in `/var/log/matdock/`; MatDock liest sie mit. Am Ende startet Docker neu und mit ihm alle Container des Hosts.
  Läuft MatDock auf demselben Host, startet es mit – die Seite verliert dann den Lauf, das Update läuft trotzdem durch.
- **Später:** Zeitfenster aus den Update-Regeln (alle Pakete und der Neustart des Hosts: Abschnitt 18).
- Hosts ohne apt (z. B. Alpine) werden als solche angezeigt; eine Bridge-Umgebung (andere MatDock) schaut selbst auf ihre Hosts.

## 14. Entdeckte Stacks: Updates an Ort und Stelle

- **Was:** Compose-Projekte, die MatDock nicht selbst deployt hat (in der Stack-Liste „discovered“), fallen jetzt auch unter die Update-Regeln. Für sie gilt die Regel ihres Environments (dahinter die globale), es gibt keine eigene Stack-Regel.
- **Nur bewegte Tags:** Ein entdecktes Projekt hat keine Image-Overrides, darum zieht die Automatik dort nur einen neuen Digest unter demselben Tag (`:latest`, `:1.27` …). Strategie *Pinned* oder ein gepinnter Service lässt es in Ruhe; eine neuere Versionsnummer bleibt ein Hinweis.
- **Wie:** Ein kurzlebiger Container mit der Docker-CLI (`docker:cli`, `--log-driver none`, Name `matdock-update-<projekt>-<hex>`) sieht den Projektordner und die Ordner der Compose- und Env-Dateien unter demselben Pfad (nur lesend) und den Docker-Socket. Er führt `docker compose -p <projekt> --project-directory <ordner> -f … pull <services>` und `up -d --no-deps <services>` aus. Die Dateien bleiben, wo sie sind; nichts wird kopiert oder geändert, relative Pfade lösen sich auf wie vorher. Pfade nennen die Compose-Labels der Container (`working_dir`, `config_files`, `environment_file`); nur absolute Pfade ohne `..`, Leerzeichen oder Anführungszeichen werden genommen.
- **Sicherheit wie bei verwalteten Stacks:** Backup vorher (Bundle des Projekts) und Health-Gate mit Rücksprung nach der Regel. Beim Rücksprung bekommen die alten Images ihre Tags zurück und dieselben Services werden ohne Pull wieder gestartet.
- **Wenn MatDock es nicht kann:** Liegen die Dateien nicht auf dem Host (sie leben im Container eines anderen Werkzeugs, z. B. einer anderen MatDock oder Dockhand, oder sind weg), hat Compose das Projekt ohne Dateien gestartet (über die Docker-API), oder erreicht MatDock Docker dort nur über TCP, dann wird nichts angefasst. Das Update wird einmal als verfügbar gemeldet – gesammelt in einer Nachricht je Environment, mit Grund je Projekt – und für dasselbe Image nicht erneut versucht. MatDock selbst und Bridge-Umgebungen sind ausgenommen.
- **Gedächtnis:** Wann ein Projekt zuletzt geprüft wurde und was gemeldet ist, liegt nur im Speicher (`UpdateAutomationState`); nach einem Neustart wird eine noch offene Meldung einmal wiederholt.

## 15. Was eine Prüfung kostet und was die Seiten zeigen (November 2026)

- **Nie `docker stats`:** Eine Update-Prüfung, ein Backup und das Health-Gate brauchen nur die Container eines Projekts. Vorher lief bei jedem Stack ein `docker stats` über alle Container des Hosts mit (auf einem beschäftigten Docker 4 bis 10 Sekunden).
- **„Check all“ fragt jeden Host einmal:** ein `docker ps` und ein `docker images` je Umgebung für alle Stacks (`UpdateCheckBatch`), und jede Registry einmal je Image und je Repository, auch wenn zehn Stacks dasselbe Image fahren.
- **Die Übersicht folgt dem Lauf:** Während eine Prüfung oder ein Update läuft, lesen sich die Zeilen der Hosts und der Stacks alle 2 Sekunden neu. Am Ende liest sich die Seite einmal ganz neu, damit auch „Update all (n)“ stimmt.
- **Die Update-Seite eines Stacks zeigt den letzten Stand:** Sie fragt Host und Registry nicht mehr bei jedem Öffnen, sondern zeigt die letzte Prüfung (höchstens 6 Stunden alt, mit Zeitpunkt). „Re-check“ prüft neu. Ein Pin oder ein anderes Image verwirft den Stand.
- **Dieselbe Aussage wie die Übersicht:** Die Seite zeigt, was die Regel des Stacks aus der Prüfung macht – auch eine neuere Version bei Strategie *Minor* oder *Latest*. „Update now“ führt genau das aus (wie „Update“ in der Übersicht), mit Backup und Health-Check wie auf der Seite angekreuzt; die Kästchen starten mit dem, was die Regel sagt.
- **Regel geändert:** Eine andere Strategie verwirft, was die Übersicht als „würde aktualisieren“ zeigt; die nächste Prüfung füllt es wieder.

## 16. Entdeckte Stacks in der Übersicht, Zeitfenster in der eigenen Zeitzone (November 2026)

- **Entdeckte Stacks stehen auf `/Updates`:** dieselbe Liste wie die verwalteten, gekennzeichnet mit *External*. Welche es gibt, kommt aus der Containerliste, die auch das Dashboard liest (letzter Stand, im Hintergrund erneuert): die Seite wartet dafür nicht auf die Hosts. Es gilt die Regel der Umgebung; der Regel-Knopf der Zeile führt dorthin.
- **Prüfen und aktualisieren von Hand:** „Check“ je Zeile und „Check all“ schauen auch auf sie (`UpdateAutomation.CheckProjectsAsync`, derselbe `UpdateCheckBatch`), „Update“ je Zeile und „Update all“ ziehen ein bewegtes Tag an Ort und Stelle (`UpdateProjectsAsync` → `RunProjectUpdateAsync`), mit Backup und Health-Gate der Regel. Der Plan liegt wie bei verwalteten Stacks im `UpdateCheckCache`; die Automatik legt ihn bei ihrem Durchlauf ebenfalls ab, darum zählt auch die Kennzahl im Dashboard die entdeckten mit.
- **Was MatDock nicht selbst kann:** Der Grund steht nach dem Versuch in der Zeile (`UpdateCheckCache.Blocked`) und der Stack zählt nicht mehr zu „Update all“. Der Knopf der Zeile bleibt: wer die Ursache behoben hat, versucht es erneut. Liegen die Compose-Dateien an einem Pfad, den MatDock nicht verwenden kann (von einem Windows-Desktop gestartet: `C:\…`), sagt die Meldung das, statt „keine Dateien“.
- **Hinweis auf neuere Versionen:** Wo die Regel einer neueren Version nicht folgt (Strategie *Tag*, oder ein entdeckter Stack), steht sie grau unter dem Ergebnis („web: 1.31-alpine available“).
- **Zeitfenster:** Eine Regel merkt sich die Zeitzone, in der ihr Fenster gesetzt wurde (`UpdatePolicy.WindowTimeZone`, IANA-Name; im Formular die des Browsers, über API und MCP `windowTimeZone`). „02 bis 04 Uhr“ ist damit 02 bis 04 Uhr auf der eigenen Uhr, im Sommer wie im Winter. Regeln von früher (ohne Zone) laufen weiter in Serverzeit, bis ihr Fenster neu gesetzt wird; das Formular nennt die Uhr, die gilt.
- **Suche und Sortierung bleiben:** Nach „Check“ oder „Update“ einer Zeile steht die Übersicht wieder mit demselben Suchbegriff da.

## 17. Die Übersicht über API und MCP (November 2026)

Was die Seite `/Updates` kann, geht auch von außen; alle drei Wege teilen sich eine Schicht (`UpdateOverview` für die Zeilen, `UpdateOperations` für die Läufe).

- **Übersicht:** `GET /api/v1/updates` bzw. das MCP-Tool `list_updates` liefern jede Zeile der Seite: verwaltete und entdeckte Stacks (`managed`), Regel, was die letzte Prüfung fand (`updates`), neuere Versionen, denen die Regel nicht folgt (`newerVersions`), Zeitpunkt (`checkedAt`) und den Grund, wenn MatDock es nicht selbst kann (`blocked`). Keine Registry wird gefragt.
- **Check all:** `POST /api/v1/updates/check` bzw. `check_updates` starten denselben Lauf wie der Knopf (ohne den Blick auf die Host-Pakete). Über MCP darf das auch ein Read-Schlüssel, weil auf den Hosts nichts geändert wird; über REST braucht jedes `POST` einen vollen Schlüssel.
- **Update all:** `POST /api/v1/updates/apply` bzw. `apply_updates` aktualisieren alles, wofür die letzte Prüfung etwas fand, nach der jeweiligen Regel. Entdeckte Stacks mit `blocked` bleiben außen vor.
- **Ein entdeckter Stack:** `POST /api/v1/stacks/{name}/actions/update` und `stack_action` mit `update` gelten jetzt auch für Stacks, die MatDock nicht deployt hat (vorher `409`). `backupFirst` erzwingt das Bundle-Backup auch dann, wenn die Regel keins verlangt.
- **Umgebung:** Diese drei Endpunkte und Tools arbeiten ohne `environment` auf allen aktivierten Umgebungen (wie die Seite ohne Auswahl in der Seitenleiste), anders als der Rest der API (dort: die lokale).
- `apiVersion` ist 4.
- **Ein verwalteter Stack über API und MCP folgt seiner Regel:** `actions/update` und `stack_action` mit `update` liefen bisher ohne Health-Check und Rollback (reines `pull` und `up -d`). Jetzt wie auf der Seite des Stacks: Plan nach Strategie (eine neuere Version wird als Image-Override gesetzt), `pull` und `up -d` auch ohne bekannte Neuerung, und mit dem Rollback der Regel (Standard: an) der Health-Check, der bei nicht gesunden Containern die alten Images zurückholt; die Operation schlägt dann mit dem Grund fehl (`rolledBack: true`). Das Bundle-Backup bleibt die Entscheidung des Aufrufers (`backupFirst`), nicht der Regel: Mattiverse sichert selbst. Wer den Health-Check für einen Stack nicht will, stellt in dessen Regel das Rollback ab.

## 18. Das Betriebssystem des Hosts über die API (November 2026)

Für einen Launcher, der die Updates des Rechners in seinem eigenen Aussehen zeigt (MatOS: Einstellungen, Updates, „Dieser Computer“), ohne dass man MatDock sieht. `apiVersion` ist 7.

- **Stand:** `GET /api/v1/host/updates` liefert, was die letzte Prüfung des Hosts fand (aus `HostUpdateCache`, fragt den Host nicht): Betriebssystem, apt ja/nein, Alter der Paketlisten, ausstehende Pakete, davon Sicherheits-Updates, die Docker-Version jetzt und danach, Neustart nötig, die Pakete einzeln, der letzte Lauf und wann zuletzt ein Neustart verlangt wurde. Ohne `?environment=` die lokale Umgebung.
- **Prüfen:** `POST /api/v1/host/updates/check` ist dieselbe Prüfung wie der Knopf der Updates-Seite (Paketlisten auffrischen, `apt-get -s dist-upgrade`), als Operation.
- **Alles aktualisieren:** `POST /api/v1/host/updates/apply` startet `apt-get update` und `apt-get upgrade --with-new-pkgs` auf dem systemd des Hosts, auf demselben Weg wie das Docker-Update (Abschnitt 13). `--with-new-pkgs` bringt einen neuen Kernel mit, entfernt aber nie ein Paket: was eine Entfernung bräuchte, bleibt zurückgehalten und steht bei der nächsten Prüfung noch da (darum nicht `dist-upgrade`, auch wenn die Prüfung so simuliert). Konfigdateien bleiben, nichts fragt nach. `{"scope":"docker"}` hebt nur die Docker-Pakete. Die Antwort nennt sofort die systemd-Einheit; die Operation folgt ihrem Log bis zum Exit-Code (höchstens 30 Minuten) und prüft danach ohne neue Listen.
- **Ein Lauf nach einem Neustart:** Hebt das Update Docker, startet Docker neu und mit ihm MatDock (und der Launcher): die Operation ist dann weg. `GET /api/v1/host/updates/runs/{unit}` liest Log und Exit-Code direkt vom Host (`/var/log/matdock`), so findet der Aufrufer das Ende trotzdem.
- **Neustart des Hosts:** `POST /api/v1/host/reboot` mit `{"confirm":"reboot"}` legt auf dem Host einen systemd-Timer an (`systemd-run --on-active=15s systemctl reboot`): die Antwort kommt vorher an, und der Neustart hängt nicht am Hilfs-Container. Während ein Update läuft: `409`. Ohne Bestätigung: `400`. Ob ein Neustart nötig ist, sagt `/var/run/reboot-required` (Debian, Ubuntu).
- **Was MatDock nicht automatisch tut:** weder alle Pakete einspielen noch neu starten. Ein Zeitfenster dafür hat der Aufrufer (MatOS: die nächtlichen automatischen Updates, nur wenn der Besitzer es einschaltet).
- **Grenzen:** nur apt (Debian, Ubuntu und Abkömmlinge); ohne systemd (Docker Desktop, WSL ohne systemd, ein Container als Host) schlägt der Start mit der Meldung des Hosts fehl. Eine Bridge-Umgebung schaut selbst auf ihre Hosts.

## 19. Warum ein Image nicht verglichen werden konnte, und eine Prüfung nur für bestimmte Stacks (November 2026)

Für MatOS (die Updates der Apps an einem Ort, mit Prüfen und Aktualisieren von dort): `apiVersion` 12, rein additiv.

- **Der Grund statt „vielleicht privat“:** Fragt MatDock eine Registry nach dem Digest eines Tags (`RegistryApiClient.LookupDigestAsync`), sagt die Antwort jetzt, warum es keinen gibt: die Registry antwortet nicht (kein Internet, sie ist weg), sie will eine Anmeldung (ein privates Image ohne Zugang unter *Registries*; mit Zugang: die Anmeldung wurde abgelehnt), sie bittet zu warten (429, ein Rate-Limit: die nächste Prüfung versucht es wieder), sie kennt das Image oder Tag nicht (404), oder ein anderer HTTP-Status. Das steht als `Note` am Image; vorher hieß jeder dieser Fälle „Registry unreachable or requires credentials.“, und ein solcher Stack sah in der Übersicht aus wie aktuell.
- **Die Images in der Übersicht:** `GET /api/v1/updates` nennt je Zeile auch `images[]` aus der letzten Prüfung: `service`, `image`, `localDigest` und `registryDigest` (gekürzt auf `sha256:` und zwölf Zeichen), `updateAvailable`, `pinned`, `newerTag` und `note`. `null`, solange der Stack nicht geprüft wurde. So zeigt ein Aufrufer, was läuft, was die Registry hat und warum ein Image nicht verglichen werden konnte.
- **Nur bestimmte Stacks prüfen:** `POST /api/v1/updates/check?stacks=a,b` prüft nur diese verwalteten Stacks (in allen Umgebungen bzw. der von `?environment=`) und keine entdeckten Projekte. Ohne `stacks` wie bisher alles. MatOS fragt so nur nach seinen Apps, nicht nach jedem Compose-Projekt des Hosts.
