package com.teamsfast.storage

import com.teamsfast.core.model.AccountInfo
import java.io.File

/** One database file per account; the account id only appears hashed (see [AccountInfo.accountKey]). */
object AccountCacheFiles {
    fun fileFor(directory: File, account: AccountInfo): File = File(directory, "cache-${account.accountKey}.db")

    /** Deletes the database and its SQLite side files (sign-out wipes the account's local data). */
    fun delete(directory: File, account: AccountInfo): Boolean {
        val db = fileFor(directory, account)
        return listOf("", "-wal", "-shm", "-journal").map { File(db.path + it) }.filter { it.exists() }.all { it.delete() }
    }
}
