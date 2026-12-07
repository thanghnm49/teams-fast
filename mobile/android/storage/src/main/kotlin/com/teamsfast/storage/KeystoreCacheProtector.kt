package com.teamsfast.storage

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import com.teamsfast.core.CacheProtector
import java.io.File
import java.security.GeneralSecurityException
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/**
 * Production [CacheProtector]. A random 256-bit data key encrypts the cache rows ([AesGcmCacheProtector]); that data key is stored only
 * wrapped (AES-GCM) by a non-exportable key in the Android Keystore, in a file excluded from backup. If the wrapped key cannot be
 * unwrapped (keystore reset, restored device) a fresh data key is created: old cache rows then fail to decrypt and count as a cache miss.
 */
object KeystoreCacheProtector {
    private const val ANDROID_KEYSTORE = "AndroidKeyStore"
    private const val KEK_ALIAS = "teamsfast.cache.kek.v1"
    private const val WRAPPED_KEY_FILE = "teamsfast-cache-key.bin"
    private const val GCM_TAG_BITS = 128
    private const val IV_SIZE = 12

    fun create(context: Context): CacheProtector {
        val file = File(context.noBackupFilesDir, WRAPPED_KEY_FILE)
        val kek = getOrCreateKek()
        val dataKey = readDataKey(file, kek) ?: AesGcmCacheProtector.generateKey().also { writeDataKey(file, kek, it) }
        return AesGcmCacheProtector(dataKey)
    }

    private fun getOrCreateKek(): SecretKey {
        val ks = KeyStore.getInstance(ANDROID_KEYSTORE).apply { load(null) }
        (ks.getKey(KEK_ALIAS, null) as? SecretKey)?.let { return it }
        val generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, ANDROID_KEYSTORE)
        generator.init(
            KeyGenParameterSpec.Builder(KEK_ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256)
                .build(),
        )
        return generator.generateKey()
    }

    private fun readDataKey(file: File, kek: SecretKey): ByteArray? {
        if (!file.exists()) return null
        return try {
            val blob = file.readBytes()
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(Cipher.DECRYPT_MODE, kek, GCMParameterSpec(GCM_TAG_BITS, blob, 0, IV_SIZE))
            cipher.doFinal(blob, IV_SIZE, blob.size - IV_SIZE).takeIf { it.size == AesGcmCacheProtector.KEY_SIZE }
        } catch (_: GeneralSecurityException) {
            null
        } catch (_: IllegalArgumentException) {
            null
        }
    }

    private fun writeDataKey(file: File, kek: SecretKey, key: ByteArray) {
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, kek)
        val ct = cipher.doFinal(key)
        file.writeBytes(cipher.iv + ct)
    }
}
