# TeknoParrot Installer

## Usage

Download `TeknoParrotInstaller.zip` from the latest GitHub release, extract it,
and run `TeknoParrotInstaller.exe` to download the required cores.

The release is a self-contained Windows x64 application. Users do not need to
install .NET 8 separately.

## Compiling

Contributors need the .NET 8 SDK or a compatible version of Visual Studio 2022.
To create the same self-contained executable produced by GitHub Actions, run:

```powershell
dotnet publish .\TPBootstrapper\TPBootstrapper.csproj -c Release -r win-x64 --self-contained true
```

The executable is written to
`TPBootstrapper\bin\Release\net8.0-windows\win-x64\publish`.

## Contributions

Pull requests are welcome, as well as issue reports. Please only file them in
English so we can understand them.
