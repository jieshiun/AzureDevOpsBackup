$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$archiveName = 'PortableGit-2.56.1-64-bit.7z.exe'
$archive = Join-Path ([System.IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N') + '-' + $archiveName)
$destination = Join-Path $PSScriptRoot 'portable'
$expectedHash = '9dd04a608ceb5f6ab32a73709e0ecb159d211da71b697c45ff81f6dd0c6b49c7'
if (Test-Path -LiteralPath $destination) {
    throw '工具目錄已存在。請先核對已解壓的版本，或另在乾淨的工作區準備發佈包。'
}

try {
    $uri = 'https://github.com/git-for-windows/git/releases/download/v2.56.1.windows.1/' + $archiveName
    Invoke-WebRequest -Uri $uri -OutFile $archive
    if ((Get-FileHash -Algorithm SHA256 -LiteralPath $archive).Hash -ne $expectedHash) {
        throw 'Portable Git 檔案雜湊與官方發行版本不符。'
    }
    New-Item -ItemType Directory -Path $destination | Out-Null
    $extractor = Start-Process -FilePath $archive -ArgumentList @('-y', ('-o"' + $destination + '"')) -WindowStyle Hidden -PassThru -Wait
    if ($extractor.ExitCode -ne 0) {
        throw 'Portable Git 解壓縮失敗。'
    }
    $version = & (Join-Path $destination 'cmd/git.exe') --version
    if ($LASTEXITCODE -ne 0 -or $version -ne 'git version 2.56.1.windows.1') {
        throw '解壓後的 Git 版本與部署基準不符。'
    }
    Write-Output $version
}
finally {
    if (Test-Path -LiteralPath $archive) {
        Remove-Item -LiteralPath $archive
    }
}

