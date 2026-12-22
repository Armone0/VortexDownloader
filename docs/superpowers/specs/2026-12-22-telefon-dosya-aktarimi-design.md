# Telefon ↔ PC dosya aktarımı (tasarım)

Durum: onaylandı (2026-12-22). "Karar" yazan maddeler kullanıcının, "Öneri" yazanlar tasarımı yazanın tercihi.

## Amaç

PDF ve görsel gibi dosyaları (1 GB altı) telefondan PC'ye ve PC'den telefona az zahmetle aktarmak.
Kablo, bulut, telefona uygulama kurma ve her seferinde QR okutma olmayacak.

**Hedef dışı:** "Paylaş" menüsünden gönderme, internet üzerinden aktarım, yarım kalan aktarımı sürdürme,
klasör gönderme, birden çok telefonu ayrı ayrı yönetme.

**Başarısızlık sayılır:** var olan dosyanın üzerine yazılması, yarım dosyanın tam gibi görünmesi,
kullanıcı açmadan ağdan erişilebilir olması.

## Yaklaşımlar

1. **Kalıcı sayfa (seçildi, Karar):** Vortex açıkken çalışan sunucu, sabit adres, bir kez QR.
2. Her seferinde QR: daha az iş ve daha kısa erişim süresi, ama her aktarımda zahmet.
3. LocalSend: kod yazmak gerekmez, ama iki cihaza ayrı uygulama kurulur.

## Kullanım

- Araç çubuğundaki düğme "Telefon" penceresini açar. "Telefon bağlantısını aç" seçilince QR çıkar. Seçenek kapalı gelir.
- Kullanıcı QR'ı okutur ve sayfayı ana ekrana ekler. Bu yalnızca bir kısayoldur; sertifika tanınmadığı için PWA özelliklerine güvenilmez.
- İlk açılışta tarayıcı sertifika uyarısı gösterir, kullanıcı geçer. Tarayıcı uyarıyı ara sıra veya adres değişince yineleyebilir. Pencere bunu önceden açıklar.
- **Telefondan PC'ye:** sayfada tarayıcının gri dosya kutusu yerine tek büyük "Dosya seç" düğmesi olur (Karar, deneme sonrası).
  Bir veya daha çok dosya seçilince ayrıca "Yükle"ye basmadan sırayla gönderilir. Her dosyanın ilerlemesi görünür.
  Bitince telefonda dosyanın PC'deki yeri yazar: "PC'de: Downloads\Telefon" (Karar, deneme sonrası).
  Dosyalar `<varsayılan indirme klasörü>\Telefon` içine onay sormadan kaydedilir (Öneri). PC'de bildirim çıkar; tıklayınca klasör açılır ve dosya seçili gelir. Bildirim kaçarsa
  "Telefon" penceresinde bu oturumda gelen dosyalar listelenir, her satırda "Klasörde göster" vardır.
- **PC'den telefona:** dosyalar "Telefon" penceresine sürüklenir veya "Dosya seç" ile eklenir. Telefondaki listede çıkar ve "İndir" ile alınır.
  Liste bellekte tutulur, Vortex kapanınca silinir. Dosyalar kopyalanmaz.
- Bağlantı gönderme kalır ve PC'de onay istemeyi sürdürür.
- "Telefonu unut" anahtarı ve sertifikayı yeniler. Eski adres hemen geçersiz olur.

## Teknik

**İlk adım, deneme:** Asıl koddan önce, atılacak küçük bir HTTPS sunucusuyla gerçek telefonda dosya yükleme, indirme ve
ana ekran kısayolu denenir. Tarayıcı, sertifika uyarısı geçildikten sonra indirmeyi engelliyorsa tasarım yeniden konuşulur.
**Sonuç (2026-12-22, Android, Samsung Internet 31):** Sayfa, yükleme ve indirme çalıştı. Ana ekran kısayolu ayrıca doğrulanmadı.

**HTTPS (Karar):** Bağlantı `SslStream` ile şifrelenir, yeni paket gerekmez. Vortex kendi sertifikasını bir kez üretir.
Özel anahtarı `AppSettings`'te `SecretProtector` ile korunarak saklanır. QR adresi ve Origin denetimi `https://` olur.
TLS el sıkışması 5 saniyelik başlık süresine dahildir. Uygulama sunucuyu hiçbir zaman sertifikasız açmaz;
sertifikasız kurucu yalnızca mevcut testler içindir. Kendi şifreleme protokolümüz yazılmaz.

**Ömür:** Sunucu pencereye değil uygulamaya bağlıdır. `StartBrowserExtensionBridge()` yanında başlar, `MainWindow_Closing`'in
gerçek çıkış dalında kapanır. 10 dakika sınırı kalkar.

**Kalıcı adres:** `AppSettings`'e üç alan eklenir: açık/kapalı, port (varsayılan 19742) ve `SecretProtector` ile korunan anahtar.
`VortexSendServer` port ve anahtarı isteğe bağlı kurucu parametresi olarak alır; mevcut testler böylece derlenir.
Port doluysa hata gösterilir, sessizce başka porta geçilmez. Ağ adresi değişince sunucu yeni adrese yeniden bağlanır ve
QR'ın yeniden okutulması gerektiği bildirilir. Açılışta ağ yoksa ağ gelince başlar.

**Yollar** (hepsi `/s/{anahtar}` altında):

| İstek | İş |
|---|---|
| `GET /` | sayfa |
| `POST /` | bağlantı gönderme (bugünkü davranış) |
| `POST /upload?name=…` | gövdesi ham dosya olan tek yükleme, `Content-Length` zorunlu |
| `GET /files` | PC'den gönderilenlerin JSON listesi: kimlik, ad, boyut |
| `GET /files/{kimlik}` | dosya indirme |

- Yükleme belleğe alınmaz, önce `.part` uzantılı dosyaya akıtılır; tamamlanınca üzerine yazmadan asıl adına taşınır. Üst sınır 2 GB (Öneri). İstemci koparsa `.part` silinir.
- Ad ve benzersizlik için mevcut `ZipEntryExtractor.GetSafeFileName` ve `CreateUniqueFile` kullanılır.
- İndirme rastgele kimlikle yapılır, istekten dosya yolu alınmaz. Türkçe adlar için `Content-Disposition` içinde `filename*` kullanılır.
- Başlıklar için 5 saniye sınırı kalır. Dosya gövdesinde toplam süre yerine 30 saniye hareketsizlik sınırı uygulanır.
- Bağlantı sınırı 4'ten 8'e çıkar.
- CSP'ye her yanıtta yenilenen nonce ile `script-src` ve `connect-src 'self'` eklenir. Dosya adları sayfaya `textContent` ile yazılır.
- Aktarım sırasında `SleepPreventer` kullanılır.

## Güvenlik

- Yerel ağ filtresi, Host ve Origin denetimi, 128 bit anahtar ve sabit süreli karşılaştırma kalır.
- **Öneri: 10 hatalı denemede kilitlenme kalkar.** Sürekli açık bir sunucuda ağdaki herhangi bir cihaz bu yolla özelliği kapatabilir.
  128 bit anahtar deneme yoluyla bulunamayacağı için kilidin sağladığı ek koruma yok denecek kadar azdır.
- HTTPS ağı dinleyenlere karşı korur. **Kalan risk:** Trafiğe müdahale edebilen biri kendi sertifikasını sunabilir ve uyarı aynı görünür.
  Bu yüzden pencerede sertifikanın parmak izi gösterilir; ortak ağda uyarı çıkarsa kullanıcı karşılaştırabilir.
- Anahtarı bilen herkes `Telefon` klasörüne dosya yazabilir ve listeye konmuş dosyaları indirebilir. Başka dosyalara erişemez, hiçbir dosya otomatik açılmaz.

## Okul ve iş yeri ağları

Bu ağlar çoğu zaman cihazların birbirini görmesini engeller; bu durumda sayfa hiç açılmaz ve uygulama bunu aşamaz.
Çözüm, PC'yi telefonun kişisel erişim noktasına bağlamaktır; dosyalar yine doğrudan iki cihaz arasında gider.
Adres değiştiği için o ağda QR bir kez daha okutulur. Pencerede kısa bir ipucu bunu söyler.

## Testler ve belgeler

- Yeni testler: tam ve yarım yükleme, aynı ad, `..\` ve ayrılmış adlar, boyut sınırı, yanlış anahtar, Türkçe adla indirme,
  bilinmeyen kimlik, silinmiş dosya, sabit port ve anahtar, TLS üzerinden aktarım, sertifikanın yeniden açılışta aynı kalması. CSP ve kilitlenme testleri yeni davranışa göre güncellenir.
- Gerçek telefonda: yükleme, indirme, ana ekran kısayolundan indirme, Vortex tepsideyken aktarım.
- README, CHANGELOG ve düğme ipucu güncellenir, SECURITY.md'nin hassas alanlar listesine eklenir. README ve pencere bugün "yalnızca pencere açıkken, en fazla 10 dakika" diyorlar.
