package net.oxog.phonebox.servermanager

import android.content.Context
import android.util.Base64
import org.json.JSONObject
import java.nio.charset.StandardCharsets
import javax.crypto.Cipher
import javax.crypto.spec.IvParameterSpec
import javax.crypto.spec.SecretKeySpec
import java.security.MessageDigest

/**
 * Saves Settings username/password per server (host:port) on this device.
 * Obfuscated at rest (not a substitute for a full password manager).
 */
class CredentialStore(ctx: Context) {
    private val prefs = ctx.getSharedPreferences(PREFS, Context.MODE_PRIVATE)
    private val keyMaterial = ctx.packageName + "|pb-sm-creds|v1"

    data class Creds(val username: String, val password: String)

    fun load(host: String, port: Int): Creds? {
        val raw = prefs.getString(key(host, port), null) ?: return null
        return try {
            val json = JSONObject(String(decode(raw), StandardCharsets.UTF_8))
            val user = json.optString("u").trim()
            val pass = json.optString("p")
            if (user.isEmpty()) null else Creds(user, pass)
        } catch (_: Exception) {
            null
        }
    }

    fun save(host: String, port: Int, username: String, password: String) {
        val user = username.trim()
        if (user.isEmpty()) {
            clear(host, port)
            return
        }
        val payload = JSONObject().put("u", user).put("p", password).toString()
            .toByteArray(StandardCharsets.UTF_8)
        prefs.edit().putString(key(host, port), encode(payload)).apply()
    }

    fun clear(host: String, port: Int) {
        prefs.edit().remove(key(host, port)).apply()
    }

    private fun key(host: String, port: Int) =
        "s:" + host.trim().lowercase() + ":" + port

    private fun secret(): ByteArray =
        MessageDigest.getInstance("SHA-256").digest(keyMaterial.toByteArray(StandardCharsets.UTF_8))

    private fun encode(plain: ByteArray): String {
        val key = SecretKeySpec(secret(), "AES")
        val cipher = Cipher.getInstance("AES/CBC/PKCS5Padding")
        val iv = ByteArray(16)
        cipher.init(Cipher.ENCRYPT_MODE, key, IvParameterSpec(iv))
        val enc = cipher.doFinal(plain)
        return Base64.encodeToString(enc, Base64.NO_WRAP)
    }

    private fun decode(b64: String): ByteArray {
        val key = SecretKeySpec(secret(), "AES")
        val cipher = Cipher.getInstance("AES/CBC/PKCS5Padding")
        val iv = ByteArray(16)
        cipher.init(Cipher.DECRYPT_MODE, key, IvParameterSpec(iv))
        return cipher.doFinal(Base64.decode(b64, Base64.NO_WRAP))
    }

    companion object {
        private const val PREFS = "pb_server_manager_creds"
    }
}
