plugins {
    id("com.android.application") version "8.7.2"
}

android {
    namespace = "com.inktether.pad"
    compileSdk = 35

    defaultConfig {
        applicationId = "com.inktether.pad"
        minSdk = 29
        targetSdk = 35
        versionCode = 3
        versionName = "2.0"
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
}
