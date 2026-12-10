# Peer TLS test identities

These deliberately public private keys are only for local-loopback protocol tests. They must never be added to app resources or used outside tests. The fixed inputs avoid spawning `keytool` during JVM tests (which can stall on Windows).

To regenerate one fixture, use `receiver` or `initiator` for `<alias>`:

```sh
keytool -genkeypair -keyalg RSA -keysize 2048 -dname "CN=Storage TLS Test <alias>" -alias <alias> -storetype PKCS12 -keystore <alias>.p12 -storepass fixture-pass -validity 36500 -noprompt
```

The opt-in C# harness uses the Android Service test runtime classpath (including these resources and JUnit). Set `STORAGE_PEER_TEST_JAVA` to the Java executable and `STORAGE_PEER_TEST_CLASSPATH` to that classpath, then run `dotnet run --project apps/windows/Storage.Pairing.Protocol.Tests`. Both directions must print a `PASS production Kotlin/C# peer enrollment` line.

## Public transit fixture

`transit.p12` is a third disposable identity for the three-device paired LAN JVM
test. `introduced.p12` is the fourth disposable identity used to verify that
a rejected exchange cannot replace one member with another. Like the other
fixtures, their password is `fixture-pass` and their private keys are
intentionally public. These keys must never represent installed devices.
