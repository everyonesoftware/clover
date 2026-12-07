pluginManagement { repositories { google(); mavenCentral(); gradlePluginPortal() } }
dependencyResolutionManagement {
    repositoriesMode.set(RepositoriesMode.FAIL_ON_PROJECT_REPOS)
    repositories {
        google()
        mavenCentral()
        exclusiveContent {
            forRepository {
                maven { url = uri("https://everyonesoftware.github.io/android-common-maven/maven2/") }
            }
            filter { includeModule("net.everyonesoftware.android", "apk-transfer") }
        }
    }
}
rootProject.name = "Clover"
include(":client", ":service", ":browser", ":denied")
