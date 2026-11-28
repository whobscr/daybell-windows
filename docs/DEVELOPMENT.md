# Development

## Requirements

- Windows 10/11.
- Visual Studio Community with the .NET desktop development workload, or .NET 10 SDK plus another editor.
- Git.

## Build and test

    dotnet restore DayBell.sln
    dotnet build DayBell.sln --configuration Release
    dotnet test DayBell.sln --configuration Release
    dotnet run --project src/DayBell.Windows/DayBell.Windows.csproj

The WPF application must be built and run on Windows. The GitHub Actions workflow uses a Windows runner.

## Current preview

The main window currently displays sample alarms to establish the desktop visual language. These are design fixtures only; no alarm CRUD, local persistence, sound, scheduling or PersonalHub connection is implemented in Phase 1.
