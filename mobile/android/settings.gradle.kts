pluginManagement {
    repositories {
        google {
            content {
                includeGroupByRegex("com.android.*")
                includeGroupByRegex("com.google.*")
                includeGroupByRegex("androidx.*")
            }
        }
        mavenCentral()
        gradlePluginPortal()
    }
}

dependencyResolutionManagement {
    repositoriesMode.set(RepositoriesMode.FAIL_ON_PROJECT_REPOS)
    repositories {
        google()
        mavenCentral()
        // MSAL Android pulls a few Microsoft-hosted artifacts (device SDK) that are not on Maven Central.
        maven {
            url = uri("https://pkgs.dev.azure.com/MicrosoftDeviceSDK/DuoSDK-Public/_packaging/Duo-SDK-Feed/maven/v1")
            content { includeGroup("com.microsoft.device.display") }
        }
    }
}

rootProject.name = "TeamsFast"

// Mirrors the desktop layering: core <- graph, storage <- sync <- app; auth (MSAL) is used by app only.
include(":app", ":core", ":graph", ":storage", ":sync", ":auth")
