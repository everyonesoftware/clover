# Peer TLS test identities

These deliberately public private keys are only for local-loopback protocol tests. They must never be added to app resources or used outside tests. The fixed inputs avoid spawning `keytool` during JVM tests (which can stall on Windows).

To regenerate one fixture, use `receiver` or `initiator` for `<alias>`:

```sh
keytool -genkeypair -keyalg RSA -keysize 2048 -dname "CN=Storage TLS Test <alias>" -alias <alias> -storetype PKCS12 -keystore <alias>.p12 -storepass fixture-pass -validity 36500 -noprompt
```

The opt-in C# harness uses the Android Service test runtime classpath (including these resources and JUnit). Set `STORAGE_PEER_TEST_JAVA` to the Java executable and `STORAGE_PEER_TEST_CLASSPATH` to that classpath, then run `dotnet run --project apps/windows/Storage.Pairing.Protocol.Tests`. Both directions must print a `PASS production Kotlin/C# peer enrollment` line.

## Android API 29 receiver fixture

`receiver.p12` is also loaded by Android instrumentation. API 29's PKCS#12
provider cannot unwrap this fixture with the PBES2/PBKDF2 defaults of modern
`keytool`. Rewrap it using SHA-1/3DES for the key and certificate bags and a
SHA-1 MAC. The weak wrapping is for this deliberately public test key only.
Keep the existing certificate and key so the pinned leaf and shared vectors
remain valid. To convert a modern copy of that same identity with OpenSSL 3:

```sh
set -o pipefail
openssl pkcs12 -in receiver-modern.p12 -passin pass:fixture-pass -noenc |
  openssl pkcs12 -export -out receiver.p12 -passout pass:fixture-pass -name receiver \
    -keypbe PBE-SHA1-3DES -certpbe PBE-SHA1-3DES -macalg sha1 -iter 10000
```

## Public transit fixture

`transit.p12` is a third disposable identity for the three-device paired LAN JVM
test. `introduced.p12` is the fourth disposable identity used to verify that
a rejected exchange cannot replace one member with another. Like the other
fixtures, their password is `fixture-pass` and their private keys are
intentionally public. These keys must never represent installed devices.
