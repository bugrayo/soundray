# Third-Party Notices

SoundRay uygulama kaynak kodu **Apache License 2.0** ile lisanslanmıştır (`LICENSE`). Uygulama, aşağıdaki üçüncü taraf bileşenleri bağımlılık olarak kullanır; bu bileşenler kendi lisanslarına tabidir.

| Bileşen | Kullanım | Lisans | Kaynak / Depo |
| --- | --- | --- | --- |
| **LibVLC / VLC** (LibVLCSharp, VideoLAN.LibVLC.Windows) | Ses çalma motoru (uygulamayla birlikte ayrı `libvlc\` klasörü + DLL olarak dağıtılır) | LGPL-2.1-or-later | https://github.com/videolan/libvlcsharp · https://code.videolan.org/videolan/vlc |
| **yt-dlp** | YouTube ses akışı çözümü ve indirme (`Tools\yt-dlp.exe`) | Unlicense | https://github.com/yt-dlp/yt-dlp |
| **YoutubeExplode** | YouTube istemcisi | MIT | https://github.com/Tyrrrz/YoutubeExplode |
| **TagLibSharp** | Ses dosyası etiket okuma/yazma | LGPL-2.1 | https://github.com/mono/taglib-sharp |
| **Microsoft Edge WebView2** (Microsoft.Web.WebView2) | Apple Music / YouTube Music giriş pencerelerinde gömülü tarayıcı | Microsoft WebView2 yazılım lisansı | https://learn.microsoft.com/microsoft-edge/webview2/ |
| **.NET / WPF** | Çalışma zamanı ve arayüz çatısı | MIT | https://github.com/dotnet/runtime · https://github.com/dotnet/wpf |

## Notlar

- LibVLC, LGPL-2.1 koşulları uyarınca ayrı DLL ve `libvlc\win-x64` klasörü olarak, statik gömme yapılmadan dağıtılır; kaynak kodu yukarıdaki adresten edinilebilir.
- Şarkı sözü verileri LRCLIB (https://lrclib.net) ve lyrics.ovh (https://lyrics.ovh) genel servislerinden alınır.
- Spotify, Apple Music ve YouTube Music adları ilgili şirketlerin ticari markalarıdır; SoundRay bu şirketlerle bağlantılı değildir.
- Bileşenlerin tam lisans metinleri kendi dağıtımlarında ve yukarıdaki depolarda yer alır.
