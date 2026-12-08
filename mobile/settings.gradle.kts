pluginManagement {
    repositories {
        google()
        mavenCentral()
        gradlePluginPortal()
    }
}

dependencyResolutionManagement {
    repositoriesMode.set(RepositoriesMode.FAIL_ON_PROJECT_REPOS)
    repositories {
        google()
        mavenCentral()
    }
}

rootProject.name = "JeekMusic"

include(":app")
include(":baselineprofile")
include(":jeektools-update")
project(":jeektools-update").projectDir = file("../JeekTools.Android/update")
include(":jeektools-sync")
project(":jeektools-sync").projectDir = file("../JeekTools.Android/sync")
