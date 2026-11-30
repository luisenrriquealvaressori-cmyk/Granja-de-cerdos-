# AgroPig / PorciApp - R8 / ProGuard Rules

# Gson data models & DTOs
-keepattributes Signature, *Annotation*
-keep class com.google.gson.** { *; }
-keep class com.example.porciapp.data.repository.** { *; }
-keep class com.example.porciapp.data.model.** { *; }
-keep class com.example.porciapp.data.auth.** { *; }
-keep class com.example.porciapp.data.local.entities.** { *; }

# Room & WorkManager
-keep class * extends androidx.room.RoomDatabase
-keep @androidx.room.Entity class *
-dontwarn androidx.room.paging.**
-keep class com.example.porciapp.data.sync.** { *; }
