#!/usr/bin/env bash
# 同 build.ps1，Git Bash 版
export DOTNET_ROOT="$HOME/.dotnet"
exec "$HOME/.dotnet/dotnet.exe" "$@"
