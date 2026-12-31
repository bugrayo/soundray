# SoundRay

**SoundRay**, birden çok müzik kaynağını (Spotify, Apple Music, YouTube Music, Yerel Müzik; isteğe bağlı SoundCloud, Internet Archive, Radyo) tek bir sade masaüstü arayüzünde birleştiren Windows müzik istemcisidir. C# / WPF (.NET 9) ile yazılmıştır; oynatma için LibVLC kullanır.

> Sürüm: **0.1.0 Beta** · Lisans: **Apache-2.0** · Geliştirici: [bugrayo](https://github.com/bugrayo)

## Özellikler

- **Tek arama, tür seçici:** Şarkı / Albüm / Sanatçı / Liste seçicileriyle açık servislerde arama; sonuçlar kaynak etiketi olmadan birleştirilir ve sorgu başına önbelleğe alınır.
- **Albüm, sanatçı ve liste detayları:** Albüm detayında kapak, yıl, parça listesi, Çal / Karıştır / İndir; sanatçı detayında öne çıkan parçalar ve albümler sekmesi; liste sonuçları ve detayı.
- **Listeler ve Kitaplık:** YouTube Music, Apple Music ve Spotify listelerini keşfetme, bağlantı yapıştırarak ekleme, “Kitaplığıma Ekle”; Spotify listelerinde oluşturma, yeniden adlandırma, silme, parça ekleme/çıkarma. Kitaplık: Listelerim, Favoriler, Son Çalınanlar, İndirilenler, Yerel Müzik.
- **Hesaplar:** Spotify tarayıcı ile bağlanır; Apple Music ve YouTube Music için uygulama içi giriş penceresi açılır (Apple `media-user-token`, YouTube Music çerezleri otomatik yakalanır). Gelişmiş seçenekte elle belirteç / `cookies.txt` yedeği vardır.
- **Oynatma:** LibVLC tabanlı oynatıcı; anında çal / duraklat, ileri / geri, karıştır, tekrar, ilerleme, ses ve sessize alma. Spotify ve Apple Music parçaları eşleşen kaynaktan (öncelikle YouTube Music) uygulama içinde çalar.
- **Şimdi Çalıyor ekranı:** Albüm kapağından yumuşakça akan bulanık arka plan; kayan, bulanıklaşan eşzamanlı sözler (LRCLIB / lyrics.ovh), ses kalitesi göstergesi (ör. `AAC · 256 kbps`) ve sıradaki parçalar.
- **İndirme:** Her parçayı indirme (gerekirse eşleşen kaynaktan otomatik yedek; 3 deneme, hata bildirimi). Albüm, sanatçı ve listeler için tek tuşla toplu indirme; zaten indirilmiş / kuyrukta / indirilemeyen parçalar atlanır. İndirilen parça tüm listelerde “İndirildi” rozetiyle görünür ve çevrimdışı çalar. MP3 dönüştürme isteğe bağlı (varsayılan kapalı).
- **İstatistikler:** Haftalık dinleme grafiği, kaynak dağılımı, en çok dinlenenler.
- **Servisler:** Her kaynağı açma/kapama anahtarları; varsayılan açık: Spotify, Apple Music, YouTube Music, Yerel Müzik.
- **Tema ve dil:** Varsayılan **Gece** paleti (beyaz / gri / siyah); Lavanta, Adaçayı, Okyanus, Gül, Kehribar paletleri. Arayüz dilleri: Türkçe, English (tam), Deutsch, Français, Español. Sistem dili Türkçe değilse varsayılan dil İngilizcedir; Ayarlar > Genel > Dil’den değiştirilebilir.

## Kurulum (Windows 10/11 x64)

GitHub **Releases** bölümünden `SoundRay-Setup-0.1.0-Beta.exe` kurulum dosyasını indirip çalıştırın. Kurulum .NET 9 çalışma zamanını içerir (ek .NET kurulumu gerekmez). Apple Music / YouTube Music giriş pencereleri için Microsoft Edge WebView2 Runtime gerekir (Windows 10/11’de genellikle kuruludur).

## Derleme

Gereksinimler: .NET 9 SDK, Windows 10/11 x64.

```powershell
# Hata ayıklama
dotnet build
.\bin\Debug\net9.0-windows\SoundRay.exe

# Yayın (kendi kendine yeterli)
dotnet publish -c Release -r win-x64 --self-contained true -o .\publish

# Kurulum dosyası (Inno Setup 6 gerekir; setup.iss proje kökünde)
ISCC.exe setup.iss   # çıktı: .\dist\SoundRay-Setup-0.1.0-Beta.exe
```

Uygulama verileri `%LocalAppData%\SoundRay` klasöründe tutulur (`settings.json`, `library.json`, `stats.json`, kapak önbelleği, giriş oturumları, `startup.log`). Eski `Tını` klasöründeki ayarlar/kitaplık ilk açılışta otomatik kopyalanır.

## Klavye Kısayolları

| Tuş | İşlev |
| --- | --- |
| `Boşluk` | Çal / Duraklat |
| `Esc` | Şimdi Çalıyor ekranını kapat |
| `Ctrl+F` | Aramaya odaklan |
| Medya tuşları | Oynat / Duraklat, Sonraki, Önceki |

## Mimari (kısa)

- `Views/`, `Controls/`, `Themes/` — WPF görünümleri, `TrackList`, `CardStrip` ve renk/stil sözlükleri.
- `ViewModels/` — MVVM katmanı (arama, katalog, kitaplık, oynatıcı, indirmeler, servisler, istatistikler, ayarlar).
- `Services/` — `AudioPlayer` (LibVLC), `LibraryService`, `DownloadManager`, `ArtworkService`, `LyricsService`, `ThemeService`, `Loc` (çok dillilik) ve `Services/Platforms/` kaynak istemcileri.
- `Tools/yt-dlp.exe` — YouTube akış/indirme çözücüsü (Unlicense).
- `Assets/` — logo (`soundray.png`, `soundray.ico`) ve çeviriler (`lang.json`).

## Performans notları

- Sayfa görünümleri ilk ziyarette oluşturulup önbellekte tutulur.
- Kitaplık değişikliklerinde tüm listeler yeniden kurulmaz; seçili liste yalnızca değiştiyse yenilenir.
- İndirilen parça eşleştirmesi normalize edilmiş anlık görüntü ve 2 sn önbellekle yapılır.
- Kapaklar `DecodeWidth` ile gösterildikleri boyuta göre çözülür; disk + bellek LRU önbelleği kullanılır.
- Parça listelerinde sanal liste (`VirtualizationMode=Recycling`) kullanılır.

> Not: WPF XAML/BAML ve yansıma kullandığı için Native AOT ve Trimming desteklenmez.

## Üçüncü Taraf Bileşenler ve Yasal Notlar

- LibVLC / LibVLCSharp (LGPL-2.1+), yt-dlp (Unlicense), YoutubeExplode (MIT), TagLibSharp (LGPL-2.1), Microsoft Edge WebView2 (Microsoft lisansı), .NET / WPF (MIT). Ayrıntılar: [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md).
- LibVLC, statik gömme yapılmadan ayrı DLL ve `libvlc\win-x64` klasörü olarak dağıtılır.
- Bu depoda telifli ses veya kapak dosyası bulunmaz; uygulama içinde gösterilen içerikler ve YouTube / Spotify / Apple Music gibi harici kaynaklar kendi kullanım şartlarına tabidir.
- SoundRay, Spotify, Apple Music veya YouTube Music ile bağlantılı değildir; bu adlar ilgili şirketlerin ticari markalarıdır.

## Lisans

[Apache License 2.0](LICENSE) — © 2026 bugrayo
