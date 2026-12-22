# 本机 PATH 上的 dotnet 是老的 6.0.417，编不动 net10.0；统一走用户目录里的 10.0.400 SDK
$env:DOTNET_ROOT = "$env:USERPROFILE\.dotnet"
$dotnet = "$env:USERPROFILE\.dotnet\dotnet.exe"
if (-not (Test-Path $dotnet)) { throw "未找到 .NET 10 SDK：$dotnet" }
& $dotnet @args
