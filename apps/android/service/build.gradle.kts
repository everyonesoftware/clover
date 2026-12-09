plugins { id("com.android.application"); id("org.jetbrains.kotlin.android") }
android {
 namespace = "com.everyonesoftware.clover.service"
 compileSdk = 36
 ndkVersion = "29.0.14206865"
 defaultConfig { applicationId = "com.everyonesoftware.clover.service"; minSdk = 26; targetSdk = 36; versionCode = 1; versionName = "0.1.0"; testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner"; ndk { abiFilters += listOf("x86_64", "arm64-v8a") } }
 compileOptions { sourceCompatibility = JavaVersion.VERSION_17; targetCompatibility = JavaVersion.VERSION_17 }
 kotlinOptions { jvmTarget = "17" }
 sourceSets["main"].jniLibs.srcDir(layout.buildDirectory.dir("generated/descriptorLibs"))
}
tasks.withType<Test>().configureEach {
 val vectors = rootProject.file("../../contracts/route-recovery-vectors.json")
 inputs.file(vectors)
 systemProperty("clover.routeVectors", vectors.absolutePath)
}

abstract class RepositoryAsset : DefaultTask() {
 @get:InputFile
 @get:PathSensitive(PathSensitivity.RELATIVE)
 abstract val contractFile: RegularFileProperty

 @get:OutputDirectory
 abstract val outputDirectory: DirectoryProperty

 @TaskAction
 fun copyContract() {
  val source = contractFile.get().asFile
  source.copyTo(outputDirectory.file("repository/${source.name}").get().asFile, overwrite = true)
 }
}
androidComponents.onVariants { variant ->
 val name = variant.name.replaceFirstChar { it.uppercaseChar() }
 val prepareRepositorySchema = tasks.register<RepositoryAsset>("prepare${name}RepositorySchema") {
  contractFile.set(rootProject.layout.projectDirectory.file("../../contracts/repository-schema.sql"))
 }
 variant.sources.assets?.addGeneratedSourceDirectory(prepareRepositorySchema, RepositoryAsset::outputDirectory)
 variant.androidTest?.let { androidTest ->
  val prepareRepositoryVectors = tasks.register<RepositoryAsset>("prepare${name}RepositoryVectors") {
   contractFile.set(rootProject.layout.projectDirectory.file("../../contracts/repository-vectors.json"))
  }
  androidTest.sources.assets?.addGeneratedSourceDirectory(prepareRepositoryVectors, RepositoryAsset::outputDirectory)
 }
}

// API 26–29 have no public Java fcntl setter; native O_NONBLOCK also closes
// poll/read races safely. SQLite is provided by Android, not the NDK.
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
 implementation(project(":client"))
 implementation("androidx.activity:activity:1.11.0")
 val cameraVersion = "1.5.1"
 implementation("androidx.camera:camera-camera2:$cameraVersion")
 implementation("androidx.camera:camera-lifecycle:$cameraVersion")
 implementation("androidx.camera:camera-view:$cameraVersion")
 implementation("com.google.zxing:core:3.5.3")
 testImplementation("junit:junit:4.13.2")
 androidTestImplementation("androidx.test:runner:1.6.2")
 androidTestImplementation("androidx.test:rules:1.6.1")
 androidTestImplementation("androidx.test.ext:junit:1.2.1")
}
