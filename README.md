# ShotKit

CleanShot-ihletésű képernyőfotó-eszköz Windowsra. Könnyű (kb. 0,5 MB-os exe), gyors (az overlay ~100–130 ms alatt jelenik meg), és **minden helyben fut**: nincs felhő, nincs feltöltés, nincs fiók.

## Mit tud

| | |
|---|---|
| **Fotó** | `PrtScn` → a képernyő befagy, húzással kijelölsz, kattintással egy egész ablakot fotózol, `Enter` a teljes monitort, `Esc` megszakítja. Nagyító pixelpontos kijelöléshez, színkód (#RRGGBB), méretkijelzés. Több monitoron és vegyes DPI mellett is működik. |
| **Ablakfotó** | Ha egy ablakra kattintasz, átlátszó hátterű PNG készül a Windows 11-es lekerekített sarkokkal és lágy árnyékkal, ami bármilyen háttéren jól mutat. Kikapcsolható a beállításokban. |
| **Előző terület újra** | `Ctrl+PrtScn` → ugyanazt a területet (vagy ablakot) fotózza újra, kijelölés nélkül. Előtte–utána képekhez. |
| **Késleltetett fotó** | `Shift+PrtScn` → 3 mp múlva (menük, hover-állapotok lefotózásához). |
| **Lebegő bélyegkép** | Fotó után a kép **már a vágólapon van**, és megjelenik bal lent (a jobb alsó sarok a Windows-értesítéseké). Hoverre: Másolás · Mentés · Szerkesztés · Kitűzés · Bezárás. **Kihúzhatod fájlként** chatbe, e-mailbe vagy az Intézőbe. A fókuszt nem veszi el, így azonnal beillesztheted. |
| **Szerkesztő** | Nyíl `A`, alakzatok `R` (téglalap, lekerekített téglalap, ellipszis, háromszög, egyenes vonal; újra `R`: következő alakzat, `L`: egyenes vonal), kiemelő `H`, számozott lépés `N`, szöveges címke `T`, tömör kitakarás `B`, pixelezés `U`, vágás `C`, kijelölés/mozgatás `V`. Színek `1–8`, vastagság `[` `]`, visszavonás `Ctrl+Z`/`Ctrl+Y`, `Shift` a 45°-os nyilakhoz és vonalakhoz, illetve négyzethez és körhöz, dupla kattintással szerkeszthető a szöveg. |
| **Szép háttér** | `G`: színátmenetes háttér, lekerekített sarkok, árnyék (Óceán / Naplemente / Menta / Grafit). Kész kép tweethez, README-hez, prezentációhoz. |
| **Okos kitakarás** | A Windows beépített, **offline** szövegfelismerője (OCR) a háttérben lehetséges titkokat keres: GitHub/OpenAI/Stripe/AWS/Slack/Google kulcsokat, JWT-t, `jelszó=…` értékeket, jelszót kapcsolati sztringben, e-mailt, publikus IP-t, kártyaszámot (Luhn-ellenőrzéssel). Ahol lehet, az alkalmazástól közvetlenül is elkéri a szöveget (UI Automation: Terminál, Jegyzettömb, Office), ami az OCR által kihagyott sorokat is látja. Találat esetén a bélyegképen „⚠ N lehetséges titok” jelvény és **Kitakarás + másolás** gomb jelenik meg. A szerkesztőben minden találat narancs keretet kap: kattintással kihagyhatod, ami nem titok, aztán a `K` vagy a **Kitakarás** gomb a kiválasztottakat takarja ki. A keret csak javaslat, a képbe nem kerül bele: ha másolásnál, mentésnél vagy kitűzésnél még maradt kiválasztott találat, a szerkesztő rákérdez. |
| **Szöveg kiolvasása** | `Ctrl+Alt+T` → kijelölöd a területet, és a felismert szöveg kerül a vágólapra. A szerkesztőben az **Aa** gomb ugyanezt csinálja. |
| **Kitűzés** | A fotó lebegő, mindig felül lévő ablakban marad (referenciának munka közben). Húzással mozgatod, görgővel nagyítod, `Ctrl`+görgővel áttetszővé teszed, dupla kattintással bezárod. |
| **Előzmények** | Tálca-ikon → *Legutóbbi fotók* (az utolsó 10 fotó, kattintással szerkeszthető). |
| **Beállítások** | Tálca-ikon → *Beállítások…*: mentési mappa (csak helyi), régi fotók automatikus törlése (soha / 1 nap / 1 hét / 30 nap / 90 nap), ablakárnyék, bélyegkép időtartama, okos kitakarás, indítás a Windowszal. |

## Adatvédelem

- A fotók **csak helyben** mentődnek: `%LOCALAPPDATA%\Shots\yyyy-MM\` (`.raw.png` + szerkesztett `.png` + kis `.json`). Ez a mappa **nem része** a OneDrive mappa-biztonsági mentésének. Automatikus mentés OneDrive-ra nincs. Saját mappát a beállításokban választhatsz, de OneDrive-ba, más felhőbe szinkronizált mappába (Dropbox, Google Drive, iCloud) vagy hálózati helyre nem enged menteni.
- Az **automatikus törlés** csak a ShotKit saját fájljait törli (a hónapmappákban lévő `20261030-142501-123.raw.png`-szerű nevű fájlokat), véglegesen, a Lomtár kihagyásával. Bekapcsoláskor előbb megmutatja, hány fotó törlődne azonnal.
- A vágólapra tett képek **kimaradnak a Win+V előzményekből és a felhős vágólap-szinkronból** (`ExcludeClipboardContentFromMonitorProcessing`).
- A kitakarás **tömör fekete doboz**. A blur és a gyenge pixelezés visszafejthető, ezért a pixelezés csak díszítésre való.
- Az OCR a Windows saját, gépen futó motorja. A szöveg nem kerül a sidecar-fájlba.
- A UI Automation csak olvas, és kihagyja a böngészőket és az Electron-appokat (Chrome, Edge, VS Code, Slack, Discord, Firefox). Ezek ugyanis egy ilyen lekérdezéstől a munkamenet hátralévő részére akadálymentes módba kapcsolnának, a VS Code például képernyőolvasó-módba vált. Ezeknél az OCR marad.

> **Fontos:** az okos kitakarás *asszisztens*, nem garancia. A Windows OCR egyes sorokat teljesen kihagy, főleg ha egy hosszú, véletlenszerű érték közvetlenül a kulcshoz tapad (`GITHUB_TOKEN=ghp_…`). A UI Automation ezeket a Terminálban és a Jegyzettömbben megtalálja, a böngészőkben és a VS Code-ban viszont nem. Ha a felismerés nem talál semmit, az nem jelenti azt, hogy a kép biztonságos. Megosztás előtt nézd át szemmel, és használd a `B` eszközt.

## Telepítés és futtatás

Követelmény: Windows 10/11 és [.NET Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) 8-as vagy újabb verziója (ajánlott: .NET 10).
A ShotKit mindig a gépen lévő legújabb .NET-tel fut (`RollForward=LatestMajor`), így egy újabb .NET telepítése után sem kell új verzió.
A .NET biztonsági frissítéseit a Windows Update telepíti, ha be van kapcsolva a *Beállítások → Windows Update → Speciális beállítások → Frissítések fogadása más Microsoft-termékekhez*.

```powershell
# Kiadási build: egyetlen ~0,5 MB-os exe a dist\ mappába
dotnet publish src/ShotKit -c Release -r win-x64 --self-contained false `
  -p:PublishReadyToRun=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist

.\dist\ShotKit.exe
```

Indítás után a tálcán ül. A tálca-ikonra kattintva fotóz, jobb gombbal megnyílik a menü (Indítás a Windowszal, mappa, kilépés). Ha az exe-t újra elindítod, az is fotót készít.

**PrtScn és a Kivágóeszköz:** Windows 11-en a PrtScn alapból a Kivágóeszközt nyitja meg. Amíg a ShotKit fut, egy billentyűzet-hook elveszi előle a `PrtScn` és a `Shift+PrtScn` billentyűt, így nem kell a Windows-beállításhoz nyúlnod. A ShotKit nem módosít semmilyen beállítást, és ha kilép, a PrtScn újra a Windowsé. Az `Alt+PrtScn` (aktív ablak a vágólapra) és a `Win+PrtScn` továbbra is a Windowsé marad. A `Ctrl+Alt+S` és a `Ctrl+Alt+T` csak a bal oldali `Alt` gombbal működik, így az `AltGr`-rel írt betűk (például az `AltGr+S` = `đ`) megmaradnak. Amikor egy rendszergazdaként futó ablak van fókuszban, a hook nem kapja meg a billentyűket: ilyenkor a ShotKit a Windowsnál regisztrált gyorsbillentyűkre vált, a `PrtScn` viszont a Kivágóeszközé lehet, ha a Windows-beállítása be van kapcsolva (ekkor használd a `Ctrl+Alt+S`-t). Ha a hook nem indul el, a ShotKit a `Ctrl+Alt+S` billentyűre vált, és értesítésben jelzi, hol kapcsolhatod ki a Windows-beállítást (*Beállítások → Akadálymentesség → Billentyűzet → „Print Screen billentyű a képernyőkivágáshoz”*).

## Fejlesztés

```powershell
dotnet build src/ShotKit
dotnet test tests/ShotKit.Tests          # titokfelismerő és gyorsbillentyű-szabályok

# Fejlesztői kapcsolók
ShotKit.exe --selftest <mappa>   # valódi fotózási folyamat egér/billentyűzet nélkül, időméréssel → report.txt
ShotKit.exe --render-ui <mappa>  # szerkesztő, bélyegkép és overlay PNG-be renderelve, mintaképpel
ShotKit.exe --ocr <mappa> [kép]  # OCR + titokfelismerés egy képen
ShotKit.exe --hooktest <mappa>   # a PrtScn / Ctrl+PrtScn billentyűzet-hook ellenőrzése szintetikus gombnyomással
ShotKit.exe --uiatest <mappa>    # UI Automation szövegolvasás egy saját tesztablakon (más alkalmazáshoz nem nyúl)
```

Felépítés (`src/ShotKit`):

| Fájl | Szerep |
|---|---|
| `CaptureSession.cs`, `OverlayWindow.cs` | Asztal befagyasztása (egy BitBlt), monitoronként egy overlay, kijelölés, ablak-snap, nagyító |
| `ThumbnailWindow.xaml(.cs)` | Lebegő bélyegkép, drag & drop, egymásra rakódás |
| `EditorWindow.xaml(.cs)`, `Annotations.cs`, `AnnotationSurface.cs` | Szerkesztő, annotációk, export |
| `WinOcr.cs` | Windows.Media.Ocr közvetlen WinRT-hívásokkal (a ~25 MB-os SDK-projekció nélkül) |
| `SecretDetector.cs`, `OcrService.cs`, `UiaText.cs` | Titok-szabályok, háttérben futó felismerés (OCR + UI Automation) |
| `WindowShot.cs` | Ablakfotó lekerekített sarkokkal és árnyékkal |
| `Settings.cs`, `SettingsWindow.xaml(.cs)` | Beállítások (helyi JSON), mappa-ellenőrzés, automatikus törlés |
| `Beauty.cs`, `PinWindow.cs` | Szép háttér, kitűzés |
| `Storage.cs`, `ClipboardService.cs` | Helyi mentés, előzményekből kizárt vágólap |
| `App.xaml.cs`, `TrayIcon.cs` | Tálca, bemelegítés, memóriakezelés |
| `HotkeyService.cs`, `KeyClaims.cs` | Billentyűzet-hook és gyorsbillentyűk; a szabályok, hogy melyik gombnyomás a ShotKité |

Teljesítmény-trükkök: egyetlen BitBlt a teljes virtuális asztalra; az első fotó előtt egyszer, láthatatlanul lefut a teljes útvonal (JIT + WPF első ablak), így az első PrtScn is ~130 ms; fotó után a nagy bitmapek felszabadulnak, a többit (legfeljebb 128 MB) viszont a Windows a memóriában tartja, így a tétlenség utáni első PrtScn sem várja meg, hogy a program visszajöjjön a lemezről.
