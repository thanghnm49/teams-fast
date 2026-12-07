package com.teamsfast.storage

import com.teamsfast.core.CacheProtector
import java.security.GeneralSecurityException
import java.security.SecureRandom
import javax.crypto.Cipher
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/**
 * AES-256-GCM protection for cached rows. Layout: version(1) | nonce(12) | ciphertext | tag(16).
 * The 32-byte key comes from the platform layer ([KeystoreCacheProtector] wraps it with the Android Keystore); JVM tests pass an
 * in-memory key. Any modification of the blob makes [unprotect] throw [java.security.GeneralSecurityException].
 */
class AesGcmCacheProtector(key: ByteArray) : CacheProtector {
    private val secretKey = run {
        require(key.size == KEY_SIZE) { "Key must be 256 bits." }
        SecretKeySpec(key, "AES")
    }
    private val random = SecureRandom()

    override fun protect(plaintext: ByteArray): ByteArray {
        val nonce = ByteArray(NONCE_SIZE).also(random::nextBytes)
        val cipher = Cipher.getInstance(TRANSFORMATION)
        cipher.init(Cipher.ENCRYPT_MODE, secretKey, GCMParameterSpec(TAG_SIZE * 8, nonce))
        val ciphertext = cipher.doFinal(plaintext)
        return ByteArray(1 + NONCE_SIZE + ciphertext.size).also {
            it[0] = VERSION
            nonce.copyInto(it, 1)
            ciphertext.copyInto(it, 1 + NONCE_SIZE)
        }
    }

    override fun unprotect(protectedData: ByteArray): ByteArray {
        if (protectedData.size < 1 + NONCE_SIZE + TAG_SIZE || protectedData[0] != VERSION) {
            throw GeneralSecurityException("Unsupported cache payload.")
        }
        val cipher = Cipher.getInstance(TRANSFORMATION)
        cipher.init(Cipher.DECRYPT_MODE, secretKey, GCMParameterSpec(TAG_SIZE * 8, protectedData, 1, NONCE_SIZE))
        return cipher.doFinal(protectedData, 1 + NONCE_SIZE, protectedData.size - 1 - NONCE_SIZE)
    }

    companion object {
        const val KEY_SIZE = 32
        private const val VERSION: Byte = 1
        private const val NONCE_SIZE = 12
        private const val TAG_SIZE = 16
        private const val TRANSFORMATION = "AES/GCM/NoPadding"

        fun generateKey(): ByteArray = ByteArray(KEY_SIZE).also { SecureRandom().nextBytes(it) }
    }
}
