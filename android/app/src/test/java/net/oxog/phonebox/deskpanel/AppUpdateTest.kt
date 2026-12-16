package net.oxog.phonebox.deskpanel

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class AppUpdateTest {
    @Test
    fun gtechBuildIsNewerThanPrevious() {
        assertTrue(AppUpdate.newer("0.9.29-gtech.20", "0.9.29-gtech.19"))
        assertFalse(AppUpdate.newer("0.9.29-gtech.19", "0.9.29-gtech.20"))
        assertFalse(AppUpdate.newer("0.9.29-gtech.20", "0.9.29-gtech.20"))
    }

    @Test
    fun coreVersionBeatsForkBuild() {
        assertTrue(AppUpdate.newer("0.9.30", "0.9.29-gtech.99"))
        assertFalse(AppUpdate.newer("0.9.29-gtech.99", "0.9.30"))
    }
}
