#!/usr/bin/env bash
# Build Tokenkessel.exe inside a WSL distribution with Mono's C# compiler, for hosts without Visual Studio.
# Targets the .NET Framework 4.8 reference assemblies (the exe runs on Windows' in-box .NET Framework 4.8).
#   normally called by build-tray.ps1 [-WslDistro <name>]; manually: wsl.exe -d <distro> -u root -- bash /mnt/<drive>/<repo>/engine-hip/windows/tray/build-tray-wsl.sh
# Needs: apt-get install mono-devel (inside the WSL distribution).
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
mkdir -p "$here/bin"
mcs -nologo -sdk:4.8 -target:winexe -optimize+ -platform:anycpu -codepage:utf8 \
    -out:"$here/bin/Tokenkessel.exe" \
    -win32icon:"$here/Tokenkessel.ico" -resource:"$here/Tokenkessel.ico,Tokenkessel.ico" \
    -r:System.Windows.Forms.dll -r:System.Drawing.dll -r:System.Web.Extensions.dll \
    "$here/Tokenkessel.cs"
ls -l "$here/bin/Tokenkessel.exe"
