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

- Abis kodenya diubah, buka Soundboard → ⚙ Setelan → kartu **Aplikasi** → **🔄 Update aplikasi**. Bisa juga lewat klik kanan ikon tray → **Update aplikasi**.
- Aplikasinya ngecek sendiri tiap ±30 detik, dan ngasih tau kalau ada versi baru di folder project ini.
- Tombolnya baru aktif setelah aplikasinya dipasang sekali lewat `pasang.cmd`, karena di situ folder project ini dicatet.

## Lisensi

- Kode di repo ini pakai lisensi **MIT** (lihat `LICENSE`): bebas dipakai, diubah, dan disebar, asal nama & teks lisensinya tetap ikut.
- Kecuali file di `lib\`: itu komponen WebView2 punya Microsoft, lisensinya di `lib\WebView2-LICENSE.txt`.
