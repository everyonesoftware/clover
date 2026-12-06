package com.everyonesoftware.clover.service

import android.os.Build
import android.system.ErrnoException
import android.system.Os
import android.system.OsConstants
import java.io.File
import java.io.FileInputStream
import java.io.FileOutputStream
import java.io.IOException
import java.security.MessageDigest
import java.util.UUID

internal object RepositoryBlobs {
    data class Content(val sha: String, val bytes: Long)
    // API 26 doesn't expose O_CLOEXEC. No subprocesses receive repository descriptors.
    private val closeOnExec = if (Build.VERSION.SDK_INT >= 27) OsConstants.O_CLOEXEC else 0
    private val readFlags = OsConstants.O_RDONLY or OsConstants.O_NONBLOCK or closeOnExec
    private val hashPattern = Regex("[a-f0-9]{64}")
    private const val OWNER_READ_WRITE = 0x180 // octal 0600

    fun prepare(root: File) {
        ensureDirectory(File(root, "blobs"))
        ensureDirectory(File(root, "staging"))
    }

    private fun ensureDirectory(dir: File) {
        if (dir.isDirectory) return
        val parent = requireNotNull(dir.absoluteFile.parentFile)
        ensureDirectory(parent)
        if (!dir.mkdir() && !dir.isDirectory) throw IOException("Cannot create repository directory: $dir")
        syncDirectory(parent)
    }

    private fun syncDirectory(dir: File) {
        val fd = Os.open(dir.path, readFlags, 0)
        try {
            if (!OsConstants.S_ISDIR(Os.fstat(fd).st_mode)) throw IOException("Not a repository directory: $dir")
            Os.fsync(fd)
        } finally { Os.close(fd) }
    }

    fun path(root: File, sha: String): File {
        if (!sha.matches(hashPattern)) repositoryFail("IntegrityError", "invalid blob hash")
        return File(File(root, "blobs"), sha)
    }

    private fun digest(source: File, output: FileOutputStream? = null): Content {
        // Check the opened inode, and avoid blocking if a nonregular path is supplied.
        val fd = Os.open(source.path, readFlags, 0)
        try {
            if (!OsConstants.S_ISREG(Os.fstat(fd).st_mode)) repositoryFail("InvalidArgument", "source must be a regular file")
            val hash = MessageDigest.getInstance("SHA-256")
            val buffer = ByteArray(65_536)
            var total = 0L
            FileInputStream(fd).use { input ->
                while (true) {
                    val count = input.read(buffer)
                    if (count < 0) break
                    output?.write(buffer, 0, count)
                    hash.update(buffer, 0, count)
                    if (total > Long.MAX_VALUE - count) repositoryFail("InvalidArgument", "file too large")
                    total += count
                }
            }
            val hex = "0123456789abcdef"
            val sha = buildString(64) {
                for (byte in hash.digest()) {
                    append(hex[(byte.toInt() and 0xff) ushr 4]); append(hex[byte.toInt() and 0x0f])
                }
            }
            return Content(sha, total)
        } finally { Os.close(fd) }
    }

    fun verify(file: File, expected: Content) {
        val actual = try {
            digest(file)
        } catch (error: Exception) {
            if (error !is IOException && error !is ErrnoException && error !is RepositoryError) throw error
            repositoryFail("IntegrityError", "blob unavailable: ${error.message}")
        }
        if (actual != expected) repositoryFail("IntegrityError", "blob hash or length mismatch")
    }

    fun ingest(root: File, source: File): Content {
        val stage = File(File(root, "staging"), UUID.randomUUID().toString())
        val fd = Os.open(stage.path, OsConstants.O_WRONLY or OsConstants.O_CREAT or OsConstants.O_EXCL or closeOnExec, OWNER_READ_WRITE)
        try {
            val content = try {
                FileOutputStream(fd).use { output -> digest(source, output).also { Os.fsync(fd) } }
            } finally { Os.close(fd) }
            val destination = path(root, content.sha)
            val exists = try {
                Os.stat(destination.path)
                true
            } catch (error: ErrnoException) {
                if (error.errno != OsConstants.ENOENT) throw error
                false
            }
            // The repository's IMMEDIATE transaction serializes competing publishers.
            if (exists) verify(destination, content) else Os.rename(stage.path, destination.path)
            // Sync on a dedup hit too: it could be an orphan from a prior failed sync.
            syncDirectory(requireNotNull(destination.parentFile))
            // Ensure newly created repository directory entries are durable even when
            // another opener saw them before their creator finished syncing.
            syncDirectory(root)
            syncDirectory(requireNotNull(root.absoluteFile.parentFile))
            return content
        } finally {
            // A process death may leave staging files or published orphans; never GC on open.
            stage.delete()
        }
    }
}
