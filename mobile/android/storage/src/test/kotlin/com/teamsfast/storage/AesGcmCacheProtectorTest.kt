package com.teamsfast.storage

import java.security.GeneralSecurityException
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Test

class AesGcmCacheProtectorTest {
    private val protector = AesGcmCacheProtector(AesGcmCacheProtector.generateKey())

    @Test
    fun round_trips_including_empty_and_unicode() {
        for (text in listOf("", "x", "Nguyễn Thị Lan nói: xin chào 😀", "a".repeat(100_000))) {
            val bytes = text.toByteArray()
            assertArrayEquals(bytes, protector.unprotect(protector.protect(bytes)))
        }
    }

    @Test
    fun ciphertext_is_randomized_and_hides_the_plaintext() {
        val plain = "secret chat title".toByteArray()
        val a = protector.protect(plain)
        val b = protector.protect(plain)
        assertFalse(a.contentEquals(b))
        assertFalse(String(a, Charsets.ISO_8859_1).contains("secret"))
        assertEquals(1, a[0].toInt())
    }

    @Test
    fun any_flipped_byte_is_detected() {
        val protectedData = protector.protect("payload".toByteArray())
        for (i in protectedData.indices) {
            val tampered = protectedData.copyOf().also { it[i] = (it[i].toInt() xor 0x01).toByte() }
            try {
                protector.unprotect(tampered)
                fail("tampering at byte $i went undetected")
            } catch (_: GeneralSecurityException) {
            }
        }
    }

    @Test
    fun truncated_or_foreign_blobs_and_other_keys_are_rejected() {
        val data = protector.protect("payload".toByteArray())
        for (bad in listOf(ByteArray(0), data.copyOf(10), data.copyOf(data.size - 1))) {
            try {
                protector.unprotect(bad)
                fail()
            } catch (_: GeneralSecurityException) {
            }
        }
        try {
            AesGcmCacheProtector(AesGcmCacheProtector.generateKey()).unprotect(data)
            fail("a different key must not decrypt")
        } catch (_: GeneralSecurityException) {
        }
    }

    @Test
    fun key_must_be_256_bits_and_generated_keys_differ() {
        try {
            AesGcmCacheProtector(ByteArray(16))
            fail()
        } catch (_: IllegalArgumentException) {
        }
        assertEquals(32, AesGcmCacheProtector.generateKey().size)
        assertTrue(!AesGcmCacheProtector.generateKey().contentEquals(AesGcmCacheProtector.generateKey()))
        assertNotEquals(0, protector.protect(ByteArray(0)).size)
    }
}
