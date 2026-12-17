package org.maccoss.dailydocket

import android.content.Context
import android.os.Build
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import org.maccoss.dailydocket.data.PhoneName
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/**
 * Which repository to sync, and the token for it. The token is encrypted with a key that never
 * leaves the Android Keystore, so a copy of the app's files does not carry a usable token.
 * (androidx.security's EncryptedSharedPreferences does the same but is deprecated.)
 */
class Settings(context: Context) {
    private val prefs = context.getSharedPreferences("settings", Context.MODE_PRIVATE)

    var repository: String
        get() = prefs.getString("repository", "") ?: ""
        set(value) = prefs.edit().putString("repository", value.trim()).apply()

    var branch: String
        get() = prefs.getString("branch", null) ?: "main"
        set(value) = prefs.edit().putString("branch", value.trim().ifEmpty { "main" }).apply()

    var phoneName: String
        get() = prefs.getString("phoneName", null) ?: PhoneName.clean(Build.MODEL ?: "phone")
        set(value) = prefs.edit().putString("phoneName", PhoneName.clean(value)).apply()

    var token: String?
        get() = prefs.getString("token", null)?.let(TokenCipher::decrypt)
        set(value) {
            if (value.isNullOrBlank()) prefs.edit().remove("token").apply()
            else prefs.edit().putString("token", TokenCipher.encrypt(value.trim())).apply()
        }

    val configured: Boolean get() = repository.isNotBlank() && token != null

    private object TokenCipher {
        private const val ALIAS = "dailydocket-github-token"

        private fun key(): SecretKey {
            val store = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
            (store.getKey(ALIAS, null) as? SecretKey)?.let { return it }
            val generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore")
            generator.init(
                KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                    .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                    .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                    .build(),
            )
            return generator.generateKey()
        }

        fun encrypt(text: String): String {
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(Cipher.ENCRYPT_MODE, key())
            val sealed = cipher.doFinal(text.toByteArray(Charsets.UTF_8))
            return Base64.encodeToString(cipher.iv, Base64.NO_WRAP) + ":" + Base64.encodeToString(sealed, Base64.NO_WRAP)
        }

        /** Null when the key is gone (the app's data was restored to another phone): enter the token again. */
        fun decrypt(text: String): String? = try {
            val (iv, sealed) = text.split(':', limit = 2).map { Base64.decode(it, Base64.NO_WRAP) }
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(Cipher.DECRYPT_MODE, key(), GCMParameterSpec(128, iv))
            String(cipher.doFinal(sealed), Charsets.UTF_8)
        } catch (e: Exception) {
            null
        }
    }
}
