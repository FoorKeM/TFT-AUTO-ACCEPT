# Compila, prueba y deja el EXE de C# en dist\csharp. Sustituira a build.ps1 en la fase 7.
$ErrorActionPreference = 'Stop'
$projectRoot = $PSScriptRoot
$outputRoot = Join-Path $projectRoot '.build-tmp\bin'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss-fff'

Push-Location -LiteralPath $projectRoot
try {
    dotnet build tests\TftAutoAccept.Tests -c Release -v quiet --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Fallo la compilacion. Se conserva el ejecutable anterior.' }

    # Las pruebas son independientes: cuatro partes a la vez.
    $tests = Join-Path $outputRoot 'TftAutoAccept.Tests\Release\net48\TftAutoAccept.Tests.exe'
    $parts = 1..4 | ForEach-Object {
        $process = Start-Process -FilePath $tests -ArgumentList '--part', "$_/4" -NoNewWindow -PassThru
        $null = $process.Handle # Necesario para leer ExitCode despues.
        $process
    }
    $parts | Wait-Process
    if ($parts | Where-Object { $_.ExitCode -ne 0 }) { throw 'Fallaron las pruebas. Se conserva el ejecutable anterior.' }

    $name = 'TFT AUTO-ACCEPT.exe'
    $stagingPath = Join-Path $projectRoot ".build-tmp\release-$stamp"
    New-Item -ItemType Directory -Path $stagingPath -Force | Out-Null
    $stagedExe = Join-Path $stagingPath $name
    Copy-Item -LiteralPath (Join-Path $outputRoot "TftAutoAccept\Release\net48\$name") -Destination $stagedExe
    & $tests --smoke $stagedExe
    if ($LASTEXITCODE -ne 0) { throw 'Fallo la comprobacion del EXE. Se conserva el ejecutable anterior.' }

    $distPath = Join-Path $projectRoot 'dist\csharp'
    $destination = Join-Path $distPath $name
    New-Item -ItemType Directory -Path $distPath -Force | Out-Null
    if (Test-Path -LiteralPath $destination) {
        $backupPath = Join-Path $distPath 'backups'
        New-Item -ItemType Directory -Path $backupPath -Force | Out-Null
        $backupFile = Join-Path $backupPath "TFT AUTO-ACCEPT-$stamp.exe"
        Copy-Item -LiteralPath $destination -Destination $backupFile
        if ((Get-FileHash -LiteralPath $destination).Hash -ne (Get-FileHash -LiteralPath $backupFile).Hash) {
            throw 'No se pudo verificar la copia de respaldo. Se conserva el ejecutable anterior.'
        }
    }
    Copy-Item -LiteralPath $stagedExe -Destination $destination -Force
    if ((Get-FileHash -LiteralPath $stagedExe).Hash -ne (Get-FileHash -LiteralPath $destination).Hash) {
        throw 'El ejecutable copiado no coincide con el verificado.'
    }
    Write-Output "Ejecutable verificado: $destination"
} finally {
    Pop-Location
}
