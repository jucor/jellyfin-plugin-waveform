#!/usr/bin/env bash
# Test of tools/refcheck with stand-ins: a "server" assembly with two methods, the same server
# without one of them, and a "plugin" built against the first that calls both. refcheck must
# pass the plugin against the first and fail it against the second, naming the missing method.
# Needs the .NET SDK: tools/local.sh test-refcheck runs it in the pinned SDK image, as CI does.
set -euo pipefail
here=$(cd "$(dirname "$0")/.." && pwd)
t=$(mktemp -d)
trap 'rm -rf "$t"' EXIT
fails=0
check() { if eval "$2"; then echo "PASS $1"; else echo "FAIL $1"; fails=$((fails + 1)); fi; }

project() {  # project DIR NAME [REFERENCE]: a class library for .NET 10
  mkdir -p "$1"
  local reference=""
  [ -z "${3:-}" ] || reference="<ItemGroup><ProjectReference Include=\"$3\" /></ItemGroup>"
  cat > "$1/$2.csproj" <<EOF2
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <AssemblyName>$2</AssemblyName>
    <AssemblyVersion>1.0.0.0</AssemblyVersion>
  </PropertyGroup>
  $reference
</Project>
EOF2
}
project "$t/server" Fake.Server
echo 'namespace Fake.Server; public static class Api { public static int Kept() => 1; public static int Dropped() => 2; }' > "$t/server/Api.cs"
project "$t/newer" Fake.Server
echo 'namespace Fake.Server; public static class Api { public static int Kept() => 1; }' > "$t/newer/Api.cs"
project "$t/plugin" Fake.Plugin "$t/server/Fake.Server.csproj"
echo 'namespace Fake.Plugin; public static class Uses { public static int Call() => Fake.Server.Api.Kept() + Fake.Server.Api.Dropped(); }' > "$t/plugin/Uses.cs"
dotnet build "$t/plugin" -o "$t/out/plugin" --nologo -v q > "$t/build.log" 2>&1 || { cat "$t/build.log"; exit 1; }
dotnet build "$t/newer" -o "$t/out/newer" --nologo -v q > "$t/build.log" 2>&1 || { cat "$t/build.log"; exit 1; }
mkdir -p "$t/out/server" && cp "$t/out/plugin/Fake.Server.dll" "$t/out/server/"

refcheck() { dotnet run --project "$here/tools/refcheck" -c Release -- "$t/out/plugin/Fake.Plugin.dll" "$@" > "$t/out.txt" 2>&1; }
refcheck "$t/out/server" && rc=0 || rc=$?
check "passes the plugin against the server it was built for (rc $rc: $(head -1 "$t/out.txt"))" '[ "$rc" = 0 ]'
refcheck "$t/out/newer" && rc=0 || rc=$?
check "fails it against a server without a method it calls, naming it (rc $rc: $(grep -m1 Dropped "$t/out.txt" || head -1 "$t/out.txt"))" \
  '[ "$rc" != 0 ] && grep -q "Dropped" "$t/out.txt"'
refcheck "$t/out/server" "$t/out/newer" && rc=0 || rc=$?
check "fails when any one of several servers lacks it (rc $rc)" '[ "$rc" != 0 ]'
echo
[ "$fails" = 0 ] && echo "OK" || { echo "FAILED: $fails check(s)"; cat "$t/out.txt"; exit 1; }
