-keep class io.nekohasekai.libbox.** { *; }
-dontwarn io.nekohasekai.libbox.**
-keep class go.** { *; }
-dontwarn go.**

-keep class com.glintbox.android.model.** { *; }
-keep class com.glintbox.android.service.IGlintService** { *; }
-keep class com.glintbox.android.service.IGlintCallback** { *; }

-keepattributes *Annotation*,Signature,InnerClasses,EnclosingMethod
-keepclassmembers class * implements kotlinx.serialization.KSerializer {
    static final kotlinx.serialization.KSerializer INSTANCE;
}
-keep,includedescriptorclasses class com.glintbox.android.model.**$$serializer { *; }
-keepclassmembers class com.glintbox.android.model.** {
    *** Companion;
}

-dontwarn org.bouncycastle.**
-dontwarn org.conscrypt.**
-dontwarn org.openjsse.**
