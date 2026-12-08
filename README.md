# Soundboard · M-VAVE SMC-PAD

Aplikasi Windows (Soundboard.exe) buat controller M-VAVE SMC-PAD:
- **Soundboard:** 32 pad (bank A/B), loop, tahan, fade, potong suara, backup.
- **Knob volume:** tiap knob ngatur volume satu aplikasi Windows, kayak Volume Mixer.
- **Tombol media:** ● ‖ ▶ ∨ ∧ buat play/pause, stop, next, previous di YouTube, Spotify, dll.
- **MIDI lewat kabel & Bluetooth** diurus sendiri, gak butuh Chrome atau Bt Midi Connector.

## Isi folder

| Folder / file | Isinya |
|---|---|
| `src\soundboard.html` | Tampilan soundboard (pad, Setelan, Backup, dll) |
| `src\KnobMixer.cs` | Kode aplikasinya: MIDI kabel & Bluetooth, knob volume, tombol media, jendela soundboard |
| `src\soundboard.ico` | Logo aplikasi (ikon exe, shortcut desktop & Start menu) |
| `lib\` | Komponen WebView2 dari Microsoft (buat nampilin soundboard di dalam aplikasi). Lisensinya: `lib\WebView2-LICENSE.txt` |
| `build\` | Hasil compile (Soundboard.exe + file pendukung). Boleh dihapus, nanti dibikin ulang. Gak ikut di GitHub |
| `_lama\` | Arsip file versi lama, gak dipakai lagi. Gak ikut di GitHub |
| `VERSION` | Nomor versi aplikasi (dicek sama aplikasi yang dipasang dari GitHub) |
| `build.cmd` | Klik dua kali: compile doang |
| `pasang.cmd` | Klik dua kali: compile + pasang ke aplikasi yang lu pakai (aplikasinya ditutup & dibuka lagi) |

## Cara pasang (dari GitHub)

1. Download repo ini (tombol **Code → Download ZIP**), terus extract.
2. Klik dua kali `pasang.cmd`. Aplikasinya di-compile, dipasang, terus langsung kebuka.
3. Colok / sambungin SMC-PAD (kabel USB atau Bluetooth), terus atur pad-nya di jendela Soundboard.

## Aplikasi yang lagi dipakai

- **Program:** `%LOCALAPPDATA%\Programs\Soundboard\`
- **Suara & setelan pad:** `%LOCALAPPDATA%\KnobMixer\WebView2\`. Bikin backup lewat ⚙ → Backup.
- **Setelan knob + kunci sambungan:** `config.txt` di folder program. Jangan dibagiin ke orang.
- **Nyala otomatis** tiap Windows hidup. Shortcut "Soundboard" ada di desktop & Start menu.

## Buat compile

- Windows 10/11 aja, gak perlu pasang apa-apa lagi. .NET Framework 4.8 sama file API Windows buat MIDI Bluetooth (`System32\WinMetadata`) udah bawaan.

## Update aplikasi

**Kalau lu pasang dari ZIP GitHub:**
- Aplikasinya ngecek GitHub sendiri (1 menit setelah nyala, terus tiap 6 jam, plus tiap buka ⚙ Setelan).
- Kalau ada versi baru, muncul notif **"Ada versi baru Soundboard"**. Buka ⚙ Setelan → kartu **Aplikasi** → **🔄 Update dari GitHub**. Aplikasinya download versi terbaru, masang, terus kebuka lagi sendiri. Suara & setelan lu gak ilang.
- Nomor versi yang lagi kepasang keliatan di kartu itu juga (file `VERSION`).

**Kalau lu ngoding di folder project ini (hasil `git clone`):**
- Abis kodenya diubah, buka ⚙ Setelan → kartu **Aplikasi** → **🔄 Update aplikasi** (atau klik kanan ikon tray → **Update aplikasi**). Yang dipasang kode di folder lu, bukan dari GitHub.
- Aplikasinya ngecek folder ini tiap ±30 detik. Tombolnya aktif setelah aplikasinya dipasang sekali lewat `pasang.cmd`.

**Buat yang ngerilis versi baru:** naikin nomor di file `VERSION` (misal `1.1.0` → `1.2.0`) bareng perubahan kodenya, terus upload ke GitHub. Aplikasi yang dipasang dari ZIP bakal ngasih notif.

## Lisensi

- Kode di repo ini pakai lisensi **MIT** (lihat `LICENSE`): bebas dipakai, diubah, dan disebar, asal nama & teks lisensinya tetap ikut.
- Kecuali file di `lib\`: itu komponen WebView2 punya Microsoft, lisensinya di `lib\WebView2-LICENSE.txt`.
