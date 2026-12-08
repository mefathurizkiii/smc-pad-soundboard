# Soundboard: compile, terus (kalau diminta) pasang ke aplikasi yang lagi dipakai.
#   .\build.ps1            compile doang, hasilnya di folder build\
#   .\build.ps1 -Install   compile + pasang ke %LOCALAPPDATA%\Programs\Soundboard (aplikasinya ditutup & dibuka lagi)
# Biasanya cukup klik dua kali build.cmd atau pasang.cmd.
param([switch]$Install)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$src = Join-Path $root 'src'
$lib = Join-Path $root 'lib'
$build = Join-Path $root 'build'
$fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
# Pas masang, semua langkah & error-nya dicatat ke build\update.log (biar kalau gagal bisa dicek penyebabnya).
if ($Install) { New-Item -ItemType Directory -Force $build | Out-Null; try { Start-Transcript -Path (Join-Path $build 'update.log') -Force | Out-Null } catch { } }
Write-Host "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')  mulai (Install=$Install)"

# API Windows (buat MIDI Bluetooth) diambil dari file bawaan Windows di System32\WinMetadata, jadi gak perlu
# pasang Windows Software Development Kit. (Kodenya sengaja gak pakai fungsi .NET yang butuh Windows.winmd dari SDK.)
$winrt = @(Get-ChildItem (Join-Path $env:WINDIR 'System32\WinMetadata') -Filter '*.winmd' | ForEach-Object { "/r:$($_.FullName)" })
if ($winrt.Count -eq 0) { throw 'File API Windows (System32\WinMetadata) gak ketemu.' }

New-Item -ItemType Directory -Force $build | Out-Null
& (Join-Path $fw 'csc.exe') /nologo /codepage:65001 /target:winexe /platform:anycpu /optimize+ "/out:$build\Soundboard.exe" `
    "/win32icon:$src\soundboard.ico" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll /r:System.Web.Extensions.dll `
    $winrt "/r:$fw\System.Runtime.dll" `
    "/r:$fw\System.Threading.Tasks.dll" "/r:$fw\System.Runtime.InteropServices.WindowsRuntime.dll" `
    "/r:$lib\Microsoft.Web.WebView2.Core.dll" "/r:$lib\Microsoft.Web.WebView2.WinForms.dll" `
    (Join-Path $src 'KnobMixer.cs')
if ($LASTEXITCODE -ne 0) { throw 'Compile gagal, lihat pesan error di atas.' }
Copy-Item (Join-Path $lib '*') $build -Force
Copy-Item (Join-Path $src 'soundboard.html') $build -Force
# Version number of this code (the app compares it with the VERSION file on GitHub).
if (Test-Path (Join-Path $root 'VERSION')) { Copy-Item (Join-Path $root 'VERSION') $build -Force }
Write-Host "Compile beres: $build\Soundboard.exe" -ForegroundColor Green

if ($Install) {
    $dst = Join-Path $env:LOCALAPPDATA 'Programs\Soundboard'
    New-Item -ItemType Directory -Force $dst | Out-Null
    $running = @(Get-Process Soundboard -ErrorAction SilentlyContinue)
    # Ditutup baik-baik dulu (kirim "tutup" ke jendela utamanya yang ngumpet), biar jalur MIDI kabel & Bluetooth
    # dilepas rapi. Dimatiin paksa cuma kalau 10 detik gak mau ketutup: matiin paksa pas port Bluetooth lagi
    # kebuka bisa bikin layanan MIDI Windows / sambungan Bluetooth-nya nyangkut.
    if ($running.Count -gt 0) {
        Add-Type -TypeDefinition @'
using System; using System.Text; using System.Runtime.InteropServices;
public static class SbClose {
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, int m, IntPtr w, IntPtr l);
    public static int CloseMain(uint pid) {
        int n = 0;
        EnumWindows((h, l) => {
            uint p; GetWindowThreadProcessId(h, out p);
            var t = new StringBuilder(256); GetWindowText(h, t, 256);
            if (p == pid && t.ToString().StartsWith("Knob Mixer")) { PostMessage(h, 0x0010, IntPtr.Zero, IntPtr.Zero); n++; }
            return true;
        }, IntPtr.Zero);
        return n;
    }
}
'@
        Write-Host 'Nutup Soundboard baik-baik...'
        foreach ($p in $running) { [SbClose]::CloseMain([uint32]$p.Id) | Out-Null }
        foreach ($p in $running) {
            if (-not $p.WaitForExit(10000)) { Write-Host 'Gak mau ketutup baik-baik, dimatiin paksa.' -ForegroundColor Yellow; $p | Stop-Process -Force; $p.WaitForExit(8000) | Out-Null }
        }
        # Tunggu mesin halaman soundboard (WebView2) ikut berhenti juga.
        for ($i = 0; $i -lt 20; $i++) {
            $left = @(Get-CimInstance Win32_Process -Filter "Name='msedgewebview2.exe'" | Where-Object { $_.CommandLine -match 'KnobMixer\\WebView2' })
            if ($left.Count -eq 0) { break }
            Start-Sleep -Milliseconds 500
        }
        Start-Sleep -Seconds 1
    }
    # config.txt (setelan knob + kunci sambungan) di folder aplikasi gak ikut ketimpa.
    # File yang lagi kepake dicoba lagi (maks 10x).
    Write-Host "Nyalin ke $dst ..."
    foreach ($f in Get-ChildItem $build -File | Where-Object { $_.Name -notin 'config.txt', 'error.log', 'update.log' }) {
        for ($try = 1; ; $try++) {
            try { Copy-Item $f.FullName $dst -Force; break }
            catch {
                if ($try -ge 10) { throw "Gagal nyalin $($f.Name): $($_.Exception.Message)" }
                Write-Host "  $($f.Name) lagi kepake, coba lagi ($try)..."
                Start-Sleep -Milliseconds 700
            }
        }
    }
    # Buat tombol "Update aplikasi": folder project ini & kapan kode yang kepasang terakhir diubah
    # (waktu file terbaru di src\ & lib\, sama persis kayak cara aplikasinya ngecek).
    $stamp = [long](Get-ChildItem $src, $lib -File | ForEach-Object { $_.LastWriteTimeUtc.Ticks } | Sort-Object | Select-Object -Last 1)
    [IO.File]::WriteAllText((Join-Path $dst 'sumber.txt'), $root)
    [IO.File]::WriteAllText((Join-Path $dst 'versi.txt'), [string]$stamp)
    Start-Process (Join-Path $dst 'Soundboard.exe') -WorkingDirectory $dst
    # Ikon di desktop & Start menu langsung ikut yang baru (Windows suka nyimpen gambar ikon lama).
    try { & (Join-Path $env:WINDIR 'System32\ie4uinit.exe') -show } catch { }
    Write-Host "Terpasang & dibuka lagi: $dst" -ForegroundColor Green
    try { Stop-Transcript | Out-Null } catch { }
}
