#!/bin/bash
# Builds the phone's half into ../app/speaker.jar. Needs a JDK and the Android SDK.
set -e
cd "$(dirname "$0")"
SDK="${LOCALAPPDATA//\\//}/Android/Sdk"
rm -rf out && mkdir out
javac --release 11 -Xlint:-options -cp "$SDK/platforms/android-35/android.jar;concentus-1.0.2.jar" -d out Speaker.java
java -cp "$SDK/build-tools/35.0.0/lib/d8.jar" com.android.tools.r8.D8 --release --min-api 26 --lib "$SDK/platforms/android-35/android.jar" --output ../app/speaker.jar out/phonedots/*.class concentus-1.0.2.jar
rm -rf out
ls -la ../app/speaker.jar
