plugins { id("com.android.application"); id("org.jetbrains.kotlin.android") }
android {
 namespace = "com.everyonesoftware.clover.service"
 compileSdk = 36
 ndkVersion = "29.0.14206865"
 defaultConfig { applicationId = "com.everyonesoftware.clover.service"; minSdk = 26; targetSdk = 36; versionCode = 1; versionName = "0.1.0"; testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner"; ndk { abiFilters += listOf("x86_64", "arm64-v8a") } }
 compileOptions { sourceCompatibility = JavaVersion.VERSION_17; targetCompatibility = JavaVersion.VERSION_17 }
 kotlinOptions { jvmTarget = "17" }
 sourceSets["main"].jniLibs.srcDir(layout.buildDirectory.dir("generated/descriptorLibs"))
 sourceSets["androidTest"].assets.srcDir(layout.buildDirectory.dir("update-fixtures"))
 sourceSets["androidTest"].assets.srcDir("src/test/resources") // Public TLS fixtures; never product assets.
}
tasks.withType<Test>().configureEach {
 val vectors = rootProject.file("../../contracts/route-recovery-vectors.json")
 inputs.file(vectors)
 systemProperty("clover.routeVectors", vectors.absolutePath)
 val meshVectors = rootProject.file("../../contracts/lan-mesh-vectors.tsv")
 inputs.file(meshVectors)
 systemProperty("clover.meshVectors", meshVectors.absolutePath)
 val pairedLanVectors = rootProject.file("../../contracts/paired-device-vectors.tsv")
 inputs.file(pairedLanVectors)
 systemProperty("clover.pairedLanVectors", pairedLanVectors.absolutePath)
}

// Scoped network sockets require ingress binding, UDP filters and packet metadata.
val compileDescriptorIo by tasks.registering {
 val source = layout.projectDirectory.file("src/main/c/descriptor_io.c")
 val destination = layout.buildDirectory.dir("generated/descriptorLibs")
 inputs.file(source)
 inputs.property("ndkVersion", android.ndkVersion)
 outputs.dir(destination)
 doLast {
  val os = System.getProperty("os.name").lowercase()
  val host = if (os.contains("windows")) "windows-x86_64" else if (os.contains("mac")) "darwin-x86_64" else "linux-x86_64"
  val suffix = if (os.contains("windows")) ".cmd" else ""
  val compilerRoot = android.ndkDirectory.resolve("toolchains/llvm/prebuilt/$host/bin")
  mapOf("x86_64" to "x86_64-linux-android26", "arm64-v8a" to "aarch64-linux-android26").forEach { (abi, target) ->
   val output = destination.get().file("$abi/libclover_descriptor_io.so").asFile
   output.parentFile.mkdirs()
   providers.exec {
    commandLine(compilerRoot.resolve("$target-clang$suffix"), "-shared", "-fPIC", "-O2", "-Wall", "-Wextra", "-Werror", "-Wl,-z,max-page-size=16384", source.asFile, "-o", output)
   }.result.get().assertNormalExitValue()
  }
 }
}
tasks.matching { it.name.startsWith("merge") && it.name.endsWith("JniLibFolders") && !it.name.contains("AndroidTest") }.configureEach { dependsOn(compileDescriptorIo) }
apply(from = rootProject.file("release.gradle"))
dependencies {
 implementation("androidx.activity:activity:1.11.0")
 implementation("net.everyonesoftware.android:apk-transfer:0.1.15")
 implementation("com.squareup.okhttp3:okhttp:4.12.0")
 implementation("org.jetbrains.kotlinx:kotlinx-coroutines-android:1.10.2")
 val cameraVersion = "1.5.1"
 implementation("androidx.camera:camera-camera2:$cameraVersion")
 implementation("androidx.camera:camera-lifecycle:$cameraVersion")
 implementation("androidx.camera:camera-view:$cameraVersion")
 implementation("com.google.zxing:core:3.5.3")
 testImplementation("junit:junit:4.13.2")
 testImplementation("org.json:json:20240303")
 testImplementation("com.squareup.okhttp3:mockwebserver:4.12.0")
 androidTestImplementation("androidx.test:runner:1.6.2")
 androidTestImplementation("androidx.test:rules:1.6.1")
 androidTestImplementation("androidx.test.ext:junit:1.2.1")
}
