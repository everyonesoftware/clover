# Clover build toolchains

- Windows: .NET 10 SDK and the Windows SDK/build tools for WinUI resources. NuGet restores the Service's SQLite dependencies. See [Windows build and validation](../apps/windows/README.md).
- Android: JDK, Android SDK and Gradle wrapper. The Kotlin repository uses Android's SQLite. The pinned NDK `29.0.14206865` builds only the Service's C descriptor/network-interface shim. See [Android build and validation](../apps/android/README.md).
- Shared validation and release tooling: Node.js and, for Windows packaging, PowerShell. Neither repository requires Cargo, Rust, or LLVM-MinGW.

## Native validation boundary

This environment has no `/dev/kvm`, so the task-owned Android emulator uses software emulation. Other applications' AVDs and the shared adb server must not be stopped. Native Windows launch remains a separate required gate; a Windows DLL or C# assembly built here is not proof of a successful Windows launch or installer.
