# TeknoParrot Installer

## Usage

Download the current Windows installer from the
[TeknoParrot download page](https://teknoparrot.com/Home/Download). Extract
`TeknoParrotInstaller_<version>.zip` outside your existing installation and
run `TeknoParrotInstaller.exe`. Avoid using an older installer over an existing folder.

The installer is self-contained. TeknoParrot UI 2.0 and its patcher require
64-bit Windows and the x64 .NET 8 runtime.

Choose an action, then select a folder. Starting the installer on its own
leaves the folder you launched it from untouched.

- **Install TeknoParrot UI 2.0** asks for an empty folder. Check the destination
  and select **Install launcher**. The installer shows download, verification,
  extraction and installation progress. Fresh installs skip migration backups.
  You can add optional components afterwards. If interrupted, choose the same
  folder and **Resume installation**. The installer checks that the release
  and the files already installed still match before continuing.
- **Upgrade from TeknoParrot UI 1.0** asks for the folder containing your
  working 1.0 launcher. Close the launcher and games first. Review the backup
  and the control conversion report before switching. Check your devices in
  2.0 before playing.
- **Repair / Restore** asks for the original installation folder. Repair or
  update a recognized 2.0 launcher here. Downgrades are blocked. If a backup
  is available, choose **Review restore** to recover offline or **Check for
  repair** to look for an update online.

Recovery works under the same Windows account, even when upgrades are paused.
The installer checks the chosen backup and saves later edits separately before
restoring. It stores backups under
`%LOCALAPPDATA%\TeknoParrot\MigrationBackups`.

The installer checks the signed Windows release information before offering
a launcher or component. Downloads and resumed files must also match the
signed size and SHA-256 digest before extraction. If verification fails,
choose **Refresh** to check for an updated release. Restoring a local backup
still works offline.

Launching from 1.0 with
`TeknoParrotInstaller.exe --migrate-from "D:\TeknoParrot"` opens the upgrade
screen with that folder selected. You still need to review and confirm the
upgrade. **Back** returns to the three choices.

Only approve a migration release if its published TeknoParrotUi.runtimeconfig.json
contains the TeknoParrot.ClassicMigration setting with value `v1` under
runtimeOptions.configProperties. Earlier 2.0 builds ignore the upgrade switches
and cannot safely prepare a staged library. The installer refuses to start
these builds for migration, even when their version and signature are valid.

## Compiling

Contributors need the .NET 8 SDK or a compatible version of Visual Studio 2022.
Release builds require the independently verified **public** manifest key.
Pass the absolute path to that public key when publishing the self-contained
Windows installer for code signing. Keep the signing key off client build
machines. Never distribute an installer built with a test key.

```powershell
dotnet publish .\TPBootstrapper\TPBootstrapper.csproj -c Release -r win-x64 --self-contained true -p:TPUpdatePublicKeyFile="D:\keys\release.pub"
```

The executable is written to
`TPBootstrapper\bin\Release\net8.0-windows\win-x64\publish`.

## Contributions

Run the installer checks with a disposable test key in an isolated output
directory. The tests sign synthetic updates and exercise the download,
installation and recovery paths in temporary folders and headless windows.

```powershell
$testDir = Join-Path $env:TEMP ("tp-installer-" + [guid]::NewGuid())
.\UpdateSecurity\TestSupport\New-TestKey.ps1 -OutDir $testDir
$localData = $env:LOCALAPPDATA
try {
    $env:TP_TEST_UPDATE_KEY = Join-Path $testDir TestKey.xml
    $env:LOCALAPPDATA = Join-Path $testDir Local
    dotnet run --project InstallerTests -c Release --artifacts-path "$testDir\build" -p:TPUpdatePublicKeyFile="$testDir\TestKey.pub"
} finally {
    $env:LOCALAPPDATA = $localData
    Remove-Item Env:\TP_TEST_UPDATE_KEY
}
```

Append `-- --catalog <path-to-json>` to the test command to inspect the
format of an existing Windows feed. This offline diagnostic skips signature
checks and cannot download or install anything.

Run `dotnet run --project UpgradeTests -c Release` on Windows for the backup,
file replacement and recovery tests. These use temporary files and interrupt
a test child process. The migration backs up the classic root Utf8Json.dll
and Metadata.catalog.json before retiring them. Other conflicting root
libraries require manual review. Restore reinstates the original files and
retains a snapshot of subsequent edits.

Pull requests are welcome, as well as issue reports. Please only file them in
English so we can understand them.
