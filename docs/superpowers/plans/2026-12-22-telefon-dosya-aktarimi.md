# Telefon ↔ PC Dosya Aktarımı Uygulama Planı

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Vortex Send'i, telefonda kalıcı duran, iki yönlü ve HTTPS'li bir dosya aktarım sayfasına çevirmek.

**Architecture:** `VortexSendServer` isteğe bağlı sabit port, anahtar ve sertifika alır; dosyaları belleğe almadan akıtır. Yeni `PhoneLink` servisi sunucuyu uygulama ömrü boyunca tutar. `VortexSendWindow` yalnızca bu servisin görünümüdür.

**Tech Stack:** .NET 9, WPF, `SslStream`, xUnit, mevcut QRCoder. Yeni paket yok.

**Spec:** `docs/superpowers/specs/2026-12-22-telefon-dosya-aktarimi-design.md`

## Global Constraints

- Ön koşul: gerçek telefonda HTTPS denemesi geçti (2026-12-22, Samsung Internet: yükleme ve indirme çalıştı; ana ekran kısayolu Görev 5'te doğrulanacak).
- Çalışma `feat/telefon-aktarimi` dalında yapılır, push edilmez. Dosyalar tek tek adıyla stage edilir; `.claude/` ve `graphify-out/` eklenmez.
- Bağlantı kapalı gelir. Uygulama sunucuyu asla sertifikasız başlatmaz.
- Varsayılan port 19742, dosya başına üst sınır 2 GB, `MaxConnections` 8, başlık süresi 5 sn, gövde hareketsizlik süresi 30 sn.
- Var olan dosyanın üzerine asla yazılmaz. Gelen klasör: `<DefaultDownloadDirectory>\Telefon`.
- Telefondan gelen bağlantılar PC'de onay istemeyi sürdürür (`RequireConfirmation: true`).
- Günlüğe anahtar yazılmaz.

## Review Focus

- 255 karakterden uzun dosya adı: kısaltılıp kaydedilir, uzantı korunur (Görev 2).
- Disk dolması veya yazma hatası: telefon hata görür, `.part` kalmaz (Görev 2).
- Sürüklenen dosyanın indirmeden önce silinmesi: 404 döner, sunucu çalışmayı sürdürür (Görev 3).
- 0 baytlık dosya: iki yönde de aktarılır (Görev 2 ve 3).
- TLS el sıkışmasını yarıda bırakan istemci: 5 saniyede düşer, bağlantı yuvası boşalır (Görev 1).

---

### Görev 1: Kalıcı kimlik ve TLS

**Files:**
- Create: `src/VortexDownloader.Core/Network/PhoneCertificate.cs`
- Modify: `src/VortexDownloader.Core/Network/VortexSendServer.cs`
- Test: `tests/VortexDownloader.Tests/VortexSendServerTests.cs`

**Interfaces:**
- Produces:
  - `static class PhoneCertificate`: `string CreatePfx()` (base64 PFX, ECDSA P-256, 820 gün), `X509Certificate2? Load(string? pfx)` (bozuksa veya 30 günden az kaldıysa null), `string Fingerprint(X509Certificate2 cert)` (SHA-256, `AA:BB:…`), `string NewToken()` (32 hex)
  - `VortexSendServer(IPAddress bindAddress, Action<string> onUrl, Func<IPAddress,bool>? isAllowedClient = null, int port = 0, string? token = null, X509Certificate2? certificate = null)`

- [ ] **Adım 1: Kalan testleri yaz**

```csharp
FixedPortAndToken_AreUsed            // Port == verilen, Token == verilen, Url "https://" ile başlar (sertifikalı)
Tls_ServesPage                       // SslStream istemcisi GET -> "HTTP/1.1 200", sunulan sertifika parmak izi aynı
Tls_PlainHttpClient_GetsNothing      // düz HTTP isteğine 200 dönmez
Tls_StalledHandshake_ReleasesSlot    // bağlan, hiç yazma -> 7 sn içinde ActiveConnections == 0
Tls_HttpOrigin_IsRejected            // Origin: http://host -> 403; https://host -> 200
Certificate_RoundTrips               // Load(CreatePfx()) parmak izi iki yüklemede aynı; Load("bozuk") == null
ManyWrongTokens_DoNotLockOutValidToken // 20 hatalı istek, sonra geçerli anahtar -> 200
```

  `TooManyWrongTokens_LocksOutEvenTheValidToken` silinir, yerine sonuncusu gelir.

- [ ] **Adım 2:** `dotnet test tests/VortexDownloader.Tests --filter VortexSendServerTests` → derleme hatası beklenir.
- [ ] **Adım 3: Uygula.** `ProcessAsync` `NetworkStream` yerine `Stream` alır. Sertifika varsa akış `SslStream` ile sarılır; el sıkışma mevcut `deadline` içindedir. Kapanışta `SslStream.ShutdownAsync` soket kapatmadan önce çağrılır. Şema tek yerde tutulur, `Url` ve Origin denetimi onu kullanır. Sertifika, Schannel geçici anahtarı kabul etmediği için PFX'ten yüklenir. `MaxBadAttempts`, `LockedOut`, `IsLockedOut` ve kullanımları silinir. `MaxConnections = 8`.
- [ ] **Adım 4:** Aynı komut → hepsi PASS.
- [ ] **Adım 5: Commit** `feat: persistent HTTPS identity for Vortex Send`

---

### Görev 2: Telefondan PC'ye yükleme

**Files:**
- Modify: `src/VortexDownloader.Core/Network/VortexSendServer.cs`, `src/VortexDownloader.Core/Common/ZipEntryExtractor.cs`
- Test: `tests/VortexDownloader.Tests/VortexSendFilesTests.cs` (yeni)

**Interfaces:**
- Consumes: Görev 1 kurucusu
- Produces:
  - kurucuya `string? uploadFolder = null, Action<string>? onFile = null` (tam yol, dosya tamamlanınca, işçi parçacığında)
  - `const long MaxUploadBytes = 2L * 1024 * 1024 * 1024`
  - `internal static string ZipEntryExtractor.MoveToUniqueName(string sourcePath, string folder, string fileName)`

- [ ] **Adım 1: Kalan testleri yaz** (her test kendi geçici klasörünü kullanır)

```csharp
Upload_SavesFileAndNotifies          // 3 MB rastgele bayt -> 200, içerik aynı, onFile yolu doğru, *.part yok
Upload_ReturnsWhereItWasSaved        // JSON {"name":"a (1).pdf","folder":"<üst klasör>\\Telefon"}; tam yol ve kullanıcı adı yok
Upload_SameName_KeepsBoth            // iki kez "a.pdf" -> "a.pdf" ve "a (1).pdf", ilki değişmemiş
Upload_UnsafeNames_StayInFolder      // [Theory] "..\\..\\x.txt", "C:\\x.txt", "CON.txt", "" -> 200, klasör dışında dosya yok
Upload_TurkishName_IsKept            // "Şema ğüı.pdf"
Upload_LongName_IsShortened          // 300 karakter + ".pdf" -> 200, ad ".pdf" ile biter
Upload_Empty_IsSaved                 // Content-Length: 0 -> 0 baytlık dosya
Upload_Aborted_LeavesNothing         // yarısını gönder, kopar -> klasör boş, onFile çağrılmadı
Upload_TooLarge_Is413                // Content-Length: 2147483649, gövde yok
Upload_WithoutLength_Is411
Upload_WrongToken_Is404              // klasör boş
Upload_ForeignOrigin_Is403           // klasör boş
Upload_WrongContentType_Is415
Upload_FolderNotWritable_Is507       // uploadFolder yerinde bir dosya var -> 507, sunucu sonraki GET'e 200 döner
```

- [ ] **Adım 2:** `dotnet test tests/VortexDownloader.Tests --filter VortexSendFilesTests` → FAIL.
- [ ] **Adım 3: Uygula.** `POST /s/{anahtar}/upload?name=` yalnızca `application/octet-stream` kabul eder. Ad `GetSafeFileName`'den geçer, gövde adı 200 karaktere kısaltılır. Akış `CreateUniqueFile(folder, ad + ".part")` dosyasına yazılır, sonra `MoveToUniqueName` ile üzerine yazmadan taşınır. Her okuma `deadline.CancelAfter(30 sn)` ile süreyi yeniler. Aktarım boyunca `SleepPreventer` açıktır; `finally` içinde kapanır, `.part` silinir. Anahtar karşılaştırması yalnızca yolun anahtar bölümüne uygulanır ve sabit süreli kalır.
- [ ] **Adım 4:** Aynı komut → PASS.
- [ ] **Adım 5: Commit** `feat: receive files from the phone`

---

### Görev 3: PC'den telefona indirme ve sayfa

**Files:**
- Create: `src/VortexDownloader.Core/Network/PhoneOutbox.cs`
- Modify: `src/VortexDownloader.Core/Network/VortexSendServer.cs`
- Test: `tests/VortexDownloader.Tests/VortexSendFilesTests.cs`

**Interfaces:**
- Produces:
  - `record PhoneOutboxItem(string Id, string Path, string Name, long Size)`
  - `sealed class PhoneOutbox` (parçacık güvenli): `PhoneOutboxItem? Add(string path)` (dosya değilse null, aynı yol ikinci kez eklenmez), `void Remove(string id)`, `IReadOnlyList<PhoneOutboxItem> Items`, `PhoneOutboxItem? Find(string id)`
  - kurucuya `PhoneOutbox? outbox = null`
  - `static string BuildPage(string token, string nonce)` (`BuildFormPage` yerine)

- [ ] **Adım 1: Kalan testleri yaz**

```csharp
Files_ListsIdNameSize_NotPath        // JSON [{id,name,size}], yanıtta klasör yolu geçmez
File_Downloads_WithTurkishName       // baytlar aynı, "filename*=UTF-8''" + yüzde kodlu "Şema.pdf", Content-Length doğru
File_Empty_Downloads
File_UnknownId_Is404                 // "..%5C..%5Cx" dahil
File_DeletedOnDisk_Is404             // sonraki GET 200
File_Removed_Is404
Outbox_IgnoresFoldersAndDuplicates
Page_ScriptUsesNonce                 // CSP'deki nonce == <script nonce>, iki yanıtta farklı; connect-src 'self' var
Page_KeepsLinkForm                   // "<form method=\"post\">" duruyor
```

- [ ] **Adım 2:** Görev 2'deki komut → FAIL.
- [ ] **Adım 3: Uygula.** `GET …/files` ve `GET …/files/{id}`. Dosya `FileShare.ReadWrite | FileShare.Delete` ile açılır, boyut açılan akıştan okunur, 64 KB parçalarla ve her yazmada yenilenen 30 sn süreyle gönderilir. İçerik türü hep `application/octet-stream`. Dosya seçici görsel olarak gizli `<input type="file" multiple>` ve ona bağlı büyük "Dosya seç" `<label>`'ıdır; klavye odağı görünür kalır. Seçim yapılınca yükleme hemen başlar, ayrı "Yükle" düğmesi yoktur. Sayfada dosya başına yüzde, bitince "PC'de: {folder}" satırı, "PC'den gelenler" listesi ve mevcut bağlantı formu bulunur. Yüklemeler XHR ile sırayla gider. Liste sayfa görünürken 5 saniyede bir yenilenir. Adlar yalnızca `textContent` ile yazılır. İndirme düz `<a href download>` bağlantısıdır.
- [ ] **Adım 4:** `dotnet test tests/VortexDownloader.Tests --filter VortexSend` → PASS.
- [ ] **Adım 5: Commit** `feat: send files to the phone`

---

### Görev 4: Uygulama ömrü ve pencere

**Files:**
- Create: `src/VortexDownloader.UI/Services/PhoneLink.cs`
- Modify: `src/VortexDownloader.UI/Services/AppSettings.cs`, `src/VortexDownloader.UI/MainWindow.xaml.cs`, `src/VortexDownloader.UI/MainWindow.xaml:832-840`, `src/VortexDownloader.UI/Views/VortexSendWindow.xaml`, `src/VortexDownloader.UI/Views/VortexSendWindow.xaml.cs`

**Interfaces:**
- Consumes: Görev 1-3
- Produces:
  - `AppSettings`: `bool PhoneLinkEnabled = false`, `int PhoneLinkPort = 19742`, `string? PhoneLinkTokenProtected`, `string? PhoneLinkCertificateProtected`
  - `sealed class PhoneLink(Action<string> onUrl, Action<string> onFile) : IDisposable`: `PhoneOutbox Outbox`, `string? Url`, `string? Fingerprint`, `string? Error`, `ObservableCollection<string> Received` (tam yollar, en yeni üstte), `event Action? Changed` (UI parçacığında), `void SetEnabled(bool)`, `void Forget()`

- [ ] **Adım 1: `PhoneLink`'i yaz.** Eksik veya çözülemeyen anahtar ve sertifika yeniden üretilip `SecretProtector` ile saklanır; koruma null dönerse sunucu açılmaz, `Error` dolar. Port doluysa `Error` "19742 portu başka bir program tarafından kullanılıyor." olur, başka port denenmez. `NetworkChange.NetworkAddressChanged` UI parçacığına alınır, 2 saniye beklenir; `FindLanAddress` değiştiyse sunucu yeniden kurulur ve `Changed` tetiklenir. Ağ yoksa `Error` dolar, ağ gelince başlar. `Forget` ikisini de yeniler, `Outbox`'ı boşaltır ve sunucuyu yeniden kurar.
- [ ] **Adım 2: Ana pencereye bağla.** `StartBrowserExtensionBridge()` ardından, ayar açıksa başlat. `MainWindow_Closing`'in gerçek çıkış dalında, köprüyle birlikte `Dispose` et. `onFile` tepsi bildirimi gösterir: "Telefondan geldi: {ad}". `VortexTrayIcon.ShowNotification` isteğe bağlı `Action? onClick = null` alır (`NIN_BALLOONUSERCLICK` = 0x0405; yeni bildirim öncekinin eylemini siler) ve tıklanınca dosya mevcut `MainViewModel` kabuk yardımcısıyla klasörde gösterilir. Adres değişince "Ağ değişti, telefonda QR'ı yeniden okut." bildirimi çıkar.
- [ ] **Adım 3: Pencereyi güncelle.** Başlık "Telefon". Aç/kapat kutusu, QR, adres, parmak izi, sürükle-bırak alanı ile "Dosya seç" düğmesi, gönderilenler listesi (satırda "Kaldır"), bu oturumda gelenler listesi (satırda "Klasörde göster"), "Gelenler klasörünü aç", "Telefonu unut" (`ConfirmDialog` ile onay). Geri sayım ve `Lifetime` silinir. Sabit metinler:
  - "İlk açılışta telefon güvenlik uyarısı gösterir, çünkü sertifikayı Vortex üretti. Ortak bir ağda uyarı çıkarsa parmak izini karşılaştır."
  - "Sayfa açılmıyorsa ağ cihazları birbirinden ayırıyor olabilir. PC'yi telefonunun kişisel erişim noktasına bağla ve QR'ı yeniden okut."
- [ ] **Adım 4:** `dotnet build VortexDownloader.sln -c Release` → 0 hata, 0 yeni uyarı. `dotnet test tests/VortexDownloader.Tests -c Release --no-build` → hepsi PASS.
- [ ] **Adım 5: Çalışan uygulamada bak.** Pencere açık ve koyu temada; aç, kapat, dosya sürükle, kaldır, unut. Uygulamayı yeniden başlatınca URL ve parmak izi aynı kalır. Çıkınca port 19742 boşalır.
- [ ] **Adım 6: Commit** `feat: always-on phone link with drag and drop`

---

### Görev 5: Belgeler ve gerçek telefon

**Files:**
- Modify: `README.md:47,103,161,208`, `SECURITY.md`, `CHANGELOG.md`

- [ ] **Adım 1: Belgeleri güncelle.** "yalnızca pencere açıkken", "10 dakika" ve "her zaman onay" ifadeleri yeni davranışı anlatır: kapalı gelir, açıkken Vortex çalıştığı sürece dinler, kendi sertifikasıyla HTTPS, dosyalar onaysız `Telefon` klasörüne, bağlantılar onaylı. CHANGELOG'a "Yayımlanmadı" başlığı açılır; sürüm numarası değişmez. SECURITY.md'nin hassas alanlar listesine telefon bağlantısı eklenir.
- [ ] **Adım 2:** `grep -rniE "10 min|10 dakika|only while (the|its) window" README.md SECURITY.md src --include=*.md --include=*.xaml` → telefon bağlantısı hakkında eski ifade kalmaz.
- [ ] **Adım 3: Kullanıcıyla gerçek telefonda dene.** PDF ve fotoğraf yükleme, indirme, ana ekran kısayolundan indirme, Vortex tepsideyken aktarım, telefonun erişim noktasında QR ile bağlanma. Denenmeyen madde raporda açıkça yazılır.
- [ ] **Adım 4:** `graphify update .` çalıştır, sonucu bildir.
- [ ] **Adım 5: Commit** `docs: describe the phone link`
