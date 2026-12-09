# Windows validation evidence

Use `../validate-linux.sh` for portable tests and a compile-only Windows Service check on Linux. The generated logs and PE/resource inventory are local evidence, not installed acceptance. Native Windows builds must generate and package the production PRI. Release acceptance runs the real tray lifecycle smoke in a disposable, unlocked Windows account. See [Windows development and validation](../README.md).
