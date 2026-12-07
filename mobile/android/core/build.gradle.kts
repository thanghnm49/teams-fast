plugins {
    alias(libs.plugins.kotlin.jvm)
}

kotlin {
    jvmToolchain(17)
}

dependencies {
    implementation(libs.kotlinx.coroutines.core)

    testImplementation(libs.junit)
    testImplementation(libs.kotlinx.coroutines.test)
    testImplementation(libs.kotlinx.serialization.json)
}

tasks.test {
    // The shared JSON test vectors live outside the Gradle project: mobile/fixtures.
    systemProperty("teamsfast.fixturesDir", rootProject.projectDir.resolve("../fixtures").canonicalPath)
    inputs.dir(rootProject.projectDir.resolve("../fixtures"))
}
