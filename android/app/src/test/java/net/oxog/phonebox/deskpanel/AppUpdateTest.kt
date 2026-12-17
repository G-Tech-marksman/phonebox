package net.oxog.phonebox.deskpanel

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class AppUpdateTest {
    @Test
    fun gtechBuildIsNewerThanPrevious() {
        assertTrue(AppUpdate.newer("0.9.29-gtech.20", "0.9.29-gtech.19"))
        assertFalse(AppUpdate.newer("0.9.29-gtech.19", "0.9.29-gtech.20"))
        assertFalse(AppUpdate.newer("0.9.29-gtech.20", "0.9.29-gtech.20"))
        assertTrue(AppUpdate.sameVersion("0.9.29-gtech.19", "v0.9.29-gtech.19"))
        assertFalse(AppUpdate.sameVersion("0.9.29-gtech.29", "0.9.29-gtech.19"))
    }

    @Test
    fun coreVersionBeatsForkBuild() {
        assertTrue(AppUpdate.newer("0.9.30", "0.9.29-gtech.99"))
        assertFalse(AppUpdate.newer("0.9.29-gtech.99", "0.9.30"))
    }

    @Test
    fun parseSumsMatchesApkName() {
        val text = """
            abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789  PhoneBox-0.9.29-gtech.29.apk
            1111111111111111111111111111111111111111111111111111111111111111  PhoneBoxAgent-0.9.29-gtech.29-win-x64.zip
        """.trimIndent()
        assertEquals(
            "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789",
            AppUpdate.parseSums(text, "PhoneBox-0.9.29-gtech.29.apk")
        )
        assertNull(AppUpdate.parseSums(text, "PhoneBox.apk"))
    }

    @Test
    fun versionedPhoneApkIgnoresDiagnostics() {
        assertTrue(AppUpdate.isVersionedPhoneApk("PhoneBox-0.9.29-gtech.32.apk"))
        assertTrue(AppUpdate.isVersionedPhoneApk("PhoneBox-0.9.9.apk"))
        assertFalse(AppUpdate.isVersionedPhoneApk("PhoneBox.apk"))
        assertFalse(AppUpdate.isVersionedPhoneApk("PhoneBox-debug-manual-pair.apk"))
        assertFalse(AppUpdate.isVersionedPhoneApk("PhoneBox-19-content-pinned-key.apk"))
        assertFalse(AppUpdate.isVersionedPhoneApk("PhoneBoxAgent-0.9.29-gtech.32-win-x64.zip"))
    }
}
