param([string]$Root='F:\Codex\Temp\EasyHiking-G1-GeoDesk')
$ErrorActionPreference='Stop'
New-Item -ItemType Directory -Path $Root -Force | Out-Null
$version='2.5.3'
$archive=Join-Path $Root "gol-$version-win.zip"
$hash='4CD7E79FB8EB8A118E868D7534B42DBD1D75106F5C59A73B41471D84E7AA04A0'
if(!(Test-Path -LiteralPath $archive)){
    Invoke-WebRequest "https://github.com/clarisma/geodesk-gol/releases/download/v$version/gol-$version-win.zip" -OutFile $archive
}
if((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $hash){
    throw "GeoDesk ZIP SHA256 不匹配，请检查 $archive"
}
$tool=Join-Path $Root 'tool'
Expand-Archive -LiteralPath $archive -DestinationPath $tool -Force
$exe=Get-ChildItem -LiteralPath $tool -Recurse -File -Filter gol.exe | Select-Object -First 1
if(!$exe -or (& $exe.FullName --version) -notmatch '2\.5\.3'){throw 'GeoDesk 版本验证失败'}
$exe.DirectoryName
