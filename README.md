# Vinyl

Bilgisayarda o an çalan medyayı plak çalarda çalıyormuş gibi gösteren bir Windows masaüstü widget'ı.

Spotify, tarayıcıdaki YouTube, Medya Oynatıcı gibi Windows'un medya panelinde görünen her uygulamayla çalışır.

## Özellikler

- **Plak:** Albüm kapağı plağın etiketi olur. Plak çalarken 33⅓ devirde döner; durunca yavaşlayarak durur.
- **İğne kolu:** Çalarken plağın üstüne iner ve şarkı ilerledikçe merkeze kayar. Fareyle sürüklenebilir:
  - plağın üstüne bırakılırsa müzik çalar,
  - kenara alınırsa müzik durur,
  - çalarken plağın başka bir yerine bırakılırsa şarkı o noktaya atlar.
- **Ses düğmesi:** Eski radyolardaki gibi döner bir düğme. Yalnızca çalan uygulamanın sesini ayarlar; uygulama bulunamazsa sistem sesini ayarlar. Sürükleyerek ya da fare tekerleğiyle kullanılır.
- **Renkler:** Arka plan ve vurgu rengi albüm kapağından alınır.
- **Kontroller:** Önceki / oynat-duraklat / sonraki düğmeleri ve tıklanabilir süre çubuğu. Düğmeler istenirse gizlenebilir.
- **Widget davranışı:** Çerçevesiz ve sürüklenebilir. "Her zaman üstte" seçeneği var, Ctrl + fare tekerleğiyle boyutu değişir. Konum ve ayarlar kaydedilir.

## Gereksinimler

- Windows 10 (sürüm 2004 / 19041) veya Windows 11
- Derlemek için [.NET 10 SDK](https://dotnet.microsoft.com/download)

## Çalıştırma

```powershell
dotnet run -c Release
```

## Tek dosya .exe olarak paketleme

```powershell
dotnet publish -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true -p:DebugType=none -o publish
```

Çıkan `publish\VinylWidget.exe` dosyası .NET kurulu olmayan bilgisayarlarda da çalışır.

## Kullanım ipuçları

| İşlem | Nasıl |
|---|---|
| Widget'ı taşımak | Herhangi bir yerinden tutup sürükle |
| Boyutu değiştirmek | Ctrl + fare tekerleği |
| Kontrol düğmelerini gizlemek | Sağ üstteki ok düğmesi veya sağ tık menüsü |
| Kapatmak | Sağ üstteki × veya sağ tık → Kapat |

## Yapı

- `MediaService.cs`: Windows medya kontrolleri (GlobalSystemMediaTransportControls) üzerinden çalan medyayı okur ve kontrol eder.
- `VolumeService.cs`: Windows ses karıştırıcısında çalan uygulamanın sesini ayarlar ([NAudio](https://github.com/naudio/NAudio)).
- `MainWindow.xaml` / `.xaml.cs`: Pikap arayüzü ve animasyonlar.
