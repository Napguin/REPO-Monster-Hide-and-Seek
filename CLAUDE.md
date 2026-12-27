# R.E.P.O. Hide 'n Seek – Übergabe & Arbeitsregeln

BepInEx-Mod für R.E.P.O.: ein Spieler jagt als echtes Monster des Spiels (Monster-Modus) oder als Spieler mit Waffe
(Classic-Modus), die anderen verstecken sich. Thunderstore-Paket `Napguin/HideAndSeekMonster` (der Name bleibt so,
damit Updates funktionieren), Anzeige-Name „R.E.P.O. Hide 'n Seek“.

- **Napguin** – Repo-Owner, Programmierung (mit KI), testet und entscheidet.
- **Flyguy** – Art & Animation: How To Play-Seiten (`pictures/how-to-play/`), Monster-Showcase-GIFs
  (`pictures/monster-showcase/`), Logo, Item-Galerie.
- Mittester: SongoCat, MadKitKat, Looley18, Stewberryicetea (Special thanks).

## Stand (Übergabe aus der Cloud-Sitzung)
- **Live auf Thunderstore:** 2.1.0. **Aktuelle Beta:** 2.1.15 (`test-builds/HideAndSeekMonster-2.1.15-beta.zip`).
- Die Betas seit 2.1.1 sind durch den automatischen Selbsttest gelaufen (solo + zwei Fenster), aber noch **nicht von
  Menschen in einer echten Runde** getestet. Testliste (Artifact mit Häkchen, Napguin hat Zugriff):
  https://claude.ai/artifact/B69boJr4k9tDXrm5nc6wkk
- Lokal eingerichtet: .NET 8 SDK, Build per NuGet, `tools/install.sh` installiert ins Gale-Profil, Selbsttest
  (`src/SelfTest.cs`, Config `Test / SelfTest`) läuft solo durch – Ablauf siehe `BUILD.md`.
- Spielversion zuletzt: **v0.5.4** (hat Item-Typen geändert: Cart-Kanone/-Laser = gun, Stäbe = launcher → Erkennung
  der Cart-Kanonen läuft jetzt über den Namen, `IsCartCannon`). Davor v0.5.2 (dieses Update schaltet die InputActions der Mod ab → `Pressed()` in
  `HideAndSeekManager.cs` schaltet sie wieder ein und liest die Tasten notfalls direkt von Maus/Tastatur).

## Nächste Schritte (vorgeschlagen)
1. Lokal bauen und in das Gale-/BepInEx-Profil installieren (siehe unten), Spiel starten, `BepInEx/LogOutput.log`
   selbst auswerten.
2. **Automatischer Selbsttest** in der Mod (per Config einschaltbar): Solo-Runde mit Testpuppen, prüft alle
   prüfbaren Punkte der Testliste (Item-Rollen, Listen nicht leer, Punkte/Wiederbeleben, Inventar, Angriffssperre
   beim Greifen, alle 28 Monster bauen sichtbar), macht Screenshots, schreibt OK/FEHLER ins Log, beendet das Spiel.
3. Was nur ein Mensch beurteilen kann (Animationen, Kamera-Gefühl, echtes 2-Spieler-Spiel), als Liste für Napguin.
4. Optional: echte `REPO_Data/Managed/Assembly-CSharp.dll` mit ilspycmd dekompilieren (lokal hat sie echte
   Methoden – die NuGet-Version ist nur ein Stub) und damit Loom (Hunch/Reach) und Headman (Chomp) richtig nachbauen.

## Arbeitsregeln
- Antworten in der Sprache des Users (meist Deutsch, manchmal Englisch). Kurz, konkret, ehrlich sagen was ungetestet ist.
- **Jede Änderung = neue Beta:** Version in **drei** Dateien erhöhen (`HideAndSeek.csproj` `<Version>`,
  `src/Plugin.cs` `Version`, `thunderstore/manifest.json` `version_number`), Eintrag `## x.y.z (beta)` oben in
  `thunderstore/CHANGELOG.md`, ZIP nach `test-builds/HideAndSeekMonster-x.y.z-beta.zip` – **nur eine Beta** im Ordner
  (alte per `git rm`), committen und auf `main` pushen.
- **Release nur mit ausdrücklichem OK von Napguin** für genau diese Version. Dann: Beta-Einträge im Changelog zu einem
  Eintrag zusammenfassen, README-Badge (`release-x.y.z`) in `README.md` anpassen, ZIP nach `release/` legen und pushen →
  `.github/workflows/publish.yml` lädt auf Thunderstore hoch (Secret `TSTORE_TOKEN`, nie anzeigen). Danach Text für das
  GitHub-Release als Markdown liefern (Release selbst legt Napguin an).
- Keine Modell-Namen/IDs in Repo-Inhalten. Keine persönlichen Daten (E-Mail, Windows-Benutzername, Photon-App-IDs aus
  Logs) in Commits oder Dateien.
- READMEs (`README.md`, `thunderstore/README.md`) bei neuen Features/Config-Einträgen mitpflegen.

## Bauen & Paketieren
```bash
dotnet build -c Release
```
- Standard holt die Referenzen aus NuGet (Feed in `nuget.config`, Paket `R.E.P.O.GameLibs.Steam` = **publizierte**
  Spiel-DLLs). `AllowUnsafeBlocks` muss an bleiben (sonst FieldAccessException im Spiel).
- Alternative: `-p:LocalLibs=<Ordner mit BepInEx- und publizierten Spiel-DLLs>`. Echte Spiel-DLLs vorher mit
  BepInEx.AssemblyPublicizer publizieren.
- `-p:GameDir=<R.E.P.O.-Ordner>` kopiert die DLL nach `BepInEx\plugins\HideAndSeekMonster`. Für Gale: DLL ins
  Profil `…\BepInEx\plugins\HideAndSeekMonster\` kopieren.
- Paket: `./pack.sh` oder manuell stagen: `thunderstore/{manifest.json,icon.png,README.md,CHANGELOG.md}` +
  `BepInEx/plugins/HideAndSeekMonster/HideAndSeekMonster.dll`, dann `zip -9`.
- Bilder: `tools/make_showcase.py` erzeugt `showcase/` und `howtoplay/` (eingebettete Ressourcen) aus `pictures/`.
  How-To-Play-Seiten heißen `Repo_hide_n_seek_rulz_finalized<N>.png` (N = Seitenreihenfolge, aktuell 21 Seiten).
  Das Skript speichert je nach Pillow-Version alle Bilder neu – unveränderte vor dem Commit zurücksetzen.

## Architektur (src/)
- `HideAndSeekManager.cs` – Kern: Runde, Phasen (Hiding → Hunting), Netzwerk (Photon RaiseEvent, EventCode 147,
  `data[0]` = Nachrichtentyp, Argumente ab `data[2]`), Host-Logik, Punkte, IMGUI, Eingaben.
- `PickPhase.cs` – Item-Zeit am Rundenstart (60 s, J = fertig/überspringen). `ItemRules.cs` – Item-Rollen nach der
  Item-Galerie (`RoleOf`: Hiders/Hunter/Both), Picker (Taste I), Waffenverbot, Greifverbot des Jägers (Defibro, Walkies).
  `TruckGate.cs` – Truck-Tür zu in der Item-Zeit, Gegner-Sperre, Heilen/Wiederbeleben nach der Runde, Reihum-Reihenfolge,
  Monster-Lautstärke. `Trackers.cs` – Fallen-Scanner / Jäger-Radar (weiße Umrisse durch Wände).
  `ItemListsSync.cs` – Host schickt Picker-Listen als Fallback. `ClassicMode.cs` – Classic-Modus, Item-Besitz,
  zurückgeben/verbraucht (`_ownedSeenMap`), Auto-Inventar (`EquipWhenReady`), Batterie-Patches.
- `AfterRound.cs` + `NextRound.cs` – nach der Runde: Wiederbeleben, 60 s Verstecke anschauen (Hider markiert,
  J-Abstimmung), Truck + 15 s Abstimmung (Monster/Map), automatischer nächster Start, Abbruch außerhalb von Levels.
  `Session.cs` – neue Lobby setzt Punkte/Besitz zurück.
- `MonsterVisual.cs` – Monster-Körper (Klon des Gegner-Prefabs), Sichtbarkeit, Schatten, Grounding.
  `MonsterAnim.cs` – Clip-Player (`AnimationClip.SampleAnimation` auf sichtbarer Basispose), Profile pro Monster
  (`AnimProfiles.BuiltIn`, **keine doppelten Keys** – sonst bricht der statische Konstruktor alle Monster),
  `ProcAnim` (prozedurale Animation für code-animierte Monster). `AnimTuner.cs` – F7-Tuner, speichert
  `BepInEx/config/HideAndSeekMonster.animations.cfg`.
- `AbilitiesRuntime.cs`, `Ability.cs` (Specials, Cooldowns, Monster→Special), `Tornado.cs`, `Lasso.cs`, `Balloons.cs`,
  `TumbleBash.cs`, `TumbleSpecials.cs`, `Minions.cs`, `ItemThrow.cs`, `LaserPatches.cs`.
- `ThirdPersonCamera.cs` (Monster), `HiderCamera.cs` (Hider, V). `Menu.cs` (F8), `DebugMenu.cs` (F7, Host),
  `Showcase.cs` (Monster Showcase + How To Play), `Lang.cs` (DE/EN-Texte), `UiUtil.cs` (nur vertikales Scrollen,
  Welt→GUI mit Letterbox).
- `SelfTest.cs` – automatischer Selbsttest (Solo-Spiel aus dem Hauptmenü, Checks, Screenshots, Spiel beenden).
  `SelfTestTruck.cs` – Truck-Tür, Gegner-Sperre, Swarm-Zeit, Menü-Maus, Lautstärke (Teil von `rules`).
  `SelfTestRules.cs` – Regeln der How-To-Play-Seiten (kurz: `--hns-selftest rules`). `SelfTestMp2.cs` – Mitspieler als Monster / Classic-Jäger (`-Test host2`). `SelfTestMp.cs` – Zwei-Spieler-Selbsttest (Host = Monster steuert, Hider-Fenster führt Befehle aus).
- Belegte Nachrichtentypen: 1–34 (u. a. 30 Inspect, 31 Pick, 32 ItemLists, 33 Revived, 34 SelfTest). Neue ab 35.

## Gelernte Fallstricke
- Physik umgefallener Spieler/Items läuft beim Host → Schubsen/Teleport von Ragdolls immer host-seitig.
- RaiseEvent an „All“ kommt beim Host erst Frames später zurück → Host-Coroutinen warten, bis `RoundActive`.
- Das Spiel zeichnet den eigenen Roboter als „ShadowsOnly“ – Schatten aus = sichtbar machen! Stattdessen Renderer aus.
- Bild ist gerendert mit Letterbox (Fenster ≠ 16:9) → `UiUtil.WorldToGui` benutzen.
- Viele Monster werden vom Spiel per Code animiert (Loom, Headman, Oogly, Tick, Bella, Spewer, Heart Hugger, Pony)
  – dort gibt es keine/leere Clips.
- `[Diag]`-Tastenlog nur im Testmodus aktiv.
- Wiederbeleben (`PlayerAvatar.Revive`) geht nur vom Host aus (ReviveRPC ist master-only) – ein Client kann sich
  nicht selbst wiederbeleben.
- Eingaben per `InputSystem.QueueStateEvent` gehen nur, wenn das Fenster Fokus hat – oder mit
  `backgroundBehavior = IgnoreFocus` (Selbsttest).

- Ein benutztes Health Pack verschwindet nicht: Das Spiel lässt die leere Hülle liegen (`ItemHealthPack.used`).
- Selbsttests müssen die Sache wirklich tun (benutzen, klicken, Blick geradeaus) und bei 0 geprüften Fällen FAIL
  melden – mehrere frühere „OK“ waren wertlos, weil sie nur simuliert oder gar nichts geprüft haben.

- Energie-Regel (Regelseite, von Napguin bestätigt): Nahkampf unendlich, alle Guns begrenzte Munition ohne Nachladen
  (auch Tranq/Pulse, keine 2-Schuss-Regel mehr), Stäbe/Drohnen usw. normale Batterie (`KeepsEnergy`); Rundenstart lädt alles auf.

- Beim Rangeln halten zwei Spieler dieselbe Gun – wer schießt, steht in `ItemToggle.playerTogglePhotonID` (`ShooterOf`).
- Beim Hosten öffnet das Spiel ein Passwort-Fenster und wartet; der Selbsttest bestätigt es selbst.

## Offene Fragen / Ideen
- Entschieden von Napguin (weicht von den How-To-Play-Seiten ab): Überlebende bekommen „Anzahl Hider“ Punkte statt 3; der
  Jäger darf die Karte weiterhin nicht benutzen.
- Startwaffe im Classic seit 2.1.15 (Flyguys Liste): erst Item, dann Bratpfanne/Schwert, mit Gun auch Prodzap – ersetzt
  „Startwaffe nach Wahl, auch Guns, unendlich“.
- Nexus Mods: ZIP ohne Thunderstore-Dateien (nur `BepInEx/plugins/HideAndSeekMonster/…dll`), Beschreibung als BBCode –
  angeboten, noch nicht gemacht.
- Ko-fi-Link für die READMEs fehlt noch.
