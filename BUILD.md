# Bauen & Hochladen

## Voraussetzungen
- .NET SDK 8 (oder neuer)

## Bauen
```bash
dotnet build -c Release
```
Die DLL landet in `bin/Release/netstandard2.1/HideAndSeekMonster.dll`.
Mit `-p:GameDir="C:\Program Files (x86)\Steam\steamapps\common\REPO"` wird sie direkt
nach `BepInEx\plugins\HideAndSeekMonster` kopiert.

## Lokal installieren & testen (Gale / r2modman)
```bash
tools/install.sh "<Profil>/BepInEx"                      # frisch gebaute DLL
tools/install.sh "<Profil>/BepInEx" test-builds/<zip>    # eine gepackte Beta
```
Spiel mit dem Profil starten wie Gale es tut:
`REPO.exe --doorstop-enabled true --doorstop-target-assembly "<Profil>\BepInEx\core\BepInEx.Preloader.dll"`.

**Selbsttest:** in `<Profil>/BepInEx/config/HideAndSeekMonster.cfg` unter `[Test]` `SelfTest = true` setzen und das
Spiel starten. Die Mod startet selbst ein Solo-Spiel, prüft alles Prüfbare, schreibt `[SelfTest] OK/FAIL`-Zeilen ins
`LogOutput.log`, legt `report.txt` + Screenshots in `<Profil>/BepInEx/HideAndSeekSelfTest/` und beendet das Spiel
(ca. 4 Minuten). Der Schalter geht beim Start von selbst wieder aus.
Nur einzelne Monster (ca. 1 Minute): `REPO.exe … --hns-selftest monsters:animal,birthday_boy`.

**Zwei-Spieler-Selbsttest** (braucht LocalMultiplayer mit Photon-App-IDs in dessen `global.cfg`):
`powershell -File tools\selftest-mp.ps1 -Profile "<Profil>\BepInEx"` startet zwei Fenster
(`--hns-selftest host` / `client`). Der Host hostet, startet echte Runden als Monster und schickt dem Hider-Fenster
Befehle (Nachrichtentyp 34). Ergebnis: `HideAndSeekSelfTest/host/report.txt` (+ `client/`), ca. 6 Minuten.
Mit `-Test host2` ist der Mitspieler das Monster und danach der Classic-Jäger (ca. 4 Minuten, Ergebnis in `host2/`).
Nur Waffen und Munition, solo: `--hns-selftest ammo` (ca. 2 Minuten). Regeln, Trackers, Seiten: `--hns-selftest rules`.

## Thunderstore-Paket
```bash
./pack.sh
```
Erstellt `dist/HideAndSeekMonster-<version>.zip`. Auf https://thunderstore.io/c/repo/create/ hochladen.

Vor jedem Upload: Version in `thunderstore/manifest.json` **und** `src/Plugin.cs` (+ `HideAndSeek.csproj`) erhöhen
und `thunderstore/CHANGELOG.md` ergänzen. Die BepInExPack-Version in `manifest.json` mit der aktuellen auf
Thunderstore abgleichen.

## Automatisch veröffentlichen (GitHub Action)
`.github/workflows/publish.yml` lädt die Mod automatisch auf Thunderstore hoch (Team **Napguin**), sobald auf `main`
eine neue Version gepusht wird (`thunderstore/manifest.json` + passende `release/HideAndSeekMonster-<version>.zip`).
Ist die Version schon auf Thunderstore, passiert nichts. Manuell starten: GitHub → Actions → "Publish to Thunderstore" → Run workflow.

Benötigt das Repository-Secret `TSTORE_TOKEN` (Service-Account-Token des Thunderstore-Teams).

### Testversionen
Neue Versionen landen zuerst in `test-builds/`. Erst wenn die ZIP nach `release/` kopiert wird, veröffentlicht die Action sie.
