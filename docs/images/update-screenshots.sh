#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
# Renders the README's screenshots (tests/BitBook.App.Tests/ReadmePictures.cs, headless, sample people only) and copies
# them into docs/images/screenshots/. Run it after a change to how the app looks, then look at the pictures.
set -euo pipefail
cd "$(dirname "$0")/../.."
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
rendered=tests/BitBook.App.Tests/bin/Debug/net10.0/layouts
dotnet build tests/BitBook.App.Tests --no-restore > /dev/null
rm -f "$rendered"/Readme-*.png   # earlier renders in the test output, so only this run's pictures are copied
dotnet test --project tests/BitBook.App.Tests --no-build --filter-class "*ReadmePictures" > /dev/null
mkdir -p docs/images/screenshots
for picture in "$rendered"/Readme-*.png; do
    name=$(basename "$picture" .png)
    cp "$picture" "docs/images/screenshots/${name#Readme-}.png"
    echo "docs/images/screenshots/${name#Readme-}.png"
done
