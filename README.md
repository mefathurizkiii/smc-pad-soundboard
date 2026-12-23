# Soundboard

**Putar efek suara saat live dengan satu tombol.** Aplikasi Windows ini dibuat untuk controller M-VAVE SMC-PAD: tekan pad untuk memutar suara, dan putar knob untuk mengatur volume tiap aplikasi. Gratis untuk 8 pad dan 2 knob.

### [⬇ Unduh Soundboard untuk Windows](https://github.com/mefathurizkiii/smc-pad-soundboard/releases/latest)

Pilih file `Soundboard-Setup-….exe` di bagian **Assets** (sekitar 2 MB).

> Belum punya SMC-PAD? Efek suara tetap bisa diputar dengan klik mouse atau tombol keyboard saat jendela Soundboard terbuka. Knob dan tombol media memerlukan controller-nya.

<img src="docs/gambar/soundboard.png" alt="Jendela Soundboard dengan 16 pad suara, dua di antaranya menyala karena sedang diputar, dan pengatur volume untuk Windows, Google Chrome, Discord, dan Spotify" width="760">

*Tampilan aplikasi dengan suara contoh. Pad yang menyala sedang diputar.*

## Yang bisa dilakukan

- **32 pad suara** dalam dua bank (A dan B). Tiap pad punya nama, warna, dan volume sendiri.
- **Tiga cara main:** sekali main, berulang, atau hanya selama pad ditahan. Tersedia juga fade dan pemotong suara.
- **Volume per aplikasi:** satu knob untuk satu aplikasi, misalnya Discord, Spotify, atau Chrome.
- **Tombol media:** putar, jeda, atau ganti lagu langsung dari controller.
- **Kabel USB atau Bluetooth**, tanpa aplikasi MIDI tambahan.
- **Backup** semua suara dan pengaturan dalam satu file.

## Versi gratis dan versi lengkap

| | Gratis | Dengan lisensi |
|---|---|---|
| **Pad suara** | 8 (PAD 1–8 di Bank A) | 32 (Bank A dan B) |
| **Knob volume** | 2 (KNOB 1–2) | 8 |
| **Fitur lain** | Semua | Semua |

Untuk membeli lisensi, buka **Setelan → Lisensi**, lalu klik **Beli lewat WhatsApp**. Lisensi berlaku untuk satu PC. Jika Windows dipasang ulang, Kode PC berubah dan Anda perlu meminta kunci baru.

Sudah memakai Soundboard sebelum versi 1.3.0? Suara Anda tidak dihapus, hanya digembok jika melebihi batas gratis. Sampaikan kepada penjual untuk meminta kunci gratis.

## Cara mulai

### 1. Pasang aplikasinya

1. Unduh dan buka file `.exe`. Tidak perlu hak administrator.
2. Jika muncul peringatan Windows, klik **Info selengkapnya → Tetap jalankan** (*More info → Run anyway*). Peringatan ini muncul karena installer belum memiliki sertifikat penerbit. Pastikan file diunduh dari halaman ini.

### 2. Isi suaranya

Seret file audio ke pad, atau klik pad yang masih kosong. Format yang didukung antara lain MP3, WAV, OGG, M4A, dan FLAC. Untuk mengubah nama, warna, atau cara mainnya, klik kanan pad tersebut.

### 3. Hubungkan SMC-PAD

1. Sambungkan SMC-PAD dengan kabel USB atau Bluetooth.
2. Buka **Setelan** (ikon ⚙), klik **Mapping pad**, lalu tekan PAD 1 sampai 16 secara berurutan.
3. Klik **Mapping knob 1–8**, lalu pilih aplikasi untuk tiap knob.

Langkah ini cukup dilakukan sekali. Untuk Bank B, ulangi langkah pad setelah pindah bank.

## Suara tidak terdengar penonton?

Soundboard memutar suara lewat speaker atau headset PC. Agar ikut terdengar di siaran, pastikan **audio desktop** ditangkap oleh OBS atau TikTok LIVE Studio.

Agar terdengar di **Discord**, Anda memerlukan kabel audio virtual, misalnya VB-CABLE:
1. Di **Setelan → Output suara**, klik **Cari speaker / headset** supaya daftar perangkat muncul.
2. Atur **Suara keluar ke** menjadi **CABLE Input**.
3. Atur **Monitor** ke headset, supaya Anda tetap mendengarnya.
4. Di Discord, pilih **CABLE Output** sebagai mikrofon.

## Pertanyaan umum

**Jendelanya ditutup, tetapi aplikasinya masih berjalan?**
Itu normal. Soundboard tetap aktif di pojok kanan bawah taskbar supaya pad tetap berfungsi. Klik kanan ikonnya, lalu pilih **Keluar** untuk menutupnya.

**Bagaimana cara memperbarui?**
Aplikasi memberi tahu jika ada versi baru. Buka **Setelan → Aplikasi**, lalu klik **Update dari GitHub**. Suara dan pengaturan Anda tetap tersimpan.

**Apakah data saya dikirim ke internet?**
Tidak. Suara dan pengaturan disimpan di PC Anda, dan lisensi diperiksa di PC Anda sendiri. Aplikasi hanya mengambil nomor versi terbaru dan daftar kunci yang dicabut dari GitHub; Kode PC dan kunci Anda tidak dikirim.

**Bagaimana cara menghapusnya?**
Lewat **Settings → Apps** di Windows. Suara dan pengaturan sengaja tidak ikut terhapus.

## Kebutuhan sistem

- Windows 10 atau 11, 64-bit
- Microsoft WebView2. Installer akan memberi tahu jika komponen ini belum ada di PC Anda
- Controller M-VAVE SMC-PAD (opsional)

## Bantuan

- TikTok: [@fathurrizkiii](https://www.tiktok.com/@fathurrizkiii)
- Discord: [Fathurrizki](https://discord.com/users/1568381578617299049)

---

Ketentuan pemakaiannya ada di [LICENSE](LICENSE). Versi 1.2.0 dan sebelumnya berlisensi MIT.

Soundboard adalah proyek pribadi dan tidak berafiliasi dengan M-VAVE.
