package com.teamsfast.app.images

import android.content.Context
import coil3.ImageLoader
import coil3.decode.DataSource
import coil3.decode.ImageSource
import coil3.fetch.FetchResult
import coil3.fetch.Fetcher
import coil3.fetch.SourceFetchResult
import coil3.key.Keyer
import coil3.request.Options
import com.teamsfast.core.html.UrlPolicy
import com.teamsfast.graph.GraphApi
import com.teamsfast.graph.GraphClient
import java.io.IOException
import java.util.concurrent.TimeUnit
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import okhttp3.OkHttpClient
import okhttp3.Request
import okio.Buffer

/**
 * An image of a message. Graph hosted content is fetched through [GraphApi.downloadGraphContent], i.e. the token-safe transport
 * (the bearer token is attached only to https://graph.microsoft.com and never follows a redirect elsewhere); every other https image
 * is fetched anonymously and without any credentials.
 */
data class ChatImageRequest(val url: String, val requiresAuthentication: Boolean)

/** Remembers the decoded pixel size of images whose markup has none, so a row keeps its height when it is realized again. */
object ImageSizeMemo {
    private const val MAX_ENTRIES = 500
    private val sizes = object : LinkedHashMap<String, Pair<Int, Int>>(64, 0.75f, true) {
        override fun removeEldestEntry(eldest: MutableMap.MutableEntry<String, Pair<Int, Int>>?) = size > MAX_ENTRIES
    }

    fun get(url: String): Pair<Int, Int>? = synchronized(sizes) { sizes[url] }

    fun put(url: String, width: Int, height: Int) {
        if (width > 0 && height > 0) synchronized(sizes) { sizes[url] = width to height }
    }

    fun clear() = synchronized(sizes) { sizes.clear() }
}

internal class ChatImageFetcher(
    private val data: ChatImageRequest,
    private val options: Options,
    private val graph: GraphApi,
    private val anonymous: OkHttpClient,
) : Fetcher {
    override suspend fun fetch(): FetchResult {
        val (bytes, type) = if (UrlPolicy.isGraphUrl(data.url)) {
            val content = graph.downloadGraphContent(data.url)
            content.bytes to content.contentType
        } else {
            downloadAnonymous()
        }
        return SourceFetchResult(ImageSource(Buffer().write(bytes), options.fileSystem), type, DataSource.NETWORK)
    }

    private suspend fun downloadAnonymous(): Pair<ByteArray, String?> = withContext(Dispatchers.IO) {
        if (UrlPolicy.tryGetImageSource(data.url) == null) throw IOException("Image URL not allowed")
        val request = Request.Builder().url(data.url).header("Accept", "image/*").get().build()
        anonymous.newCall(request).execute().use { response ->
            if (!response.isSuccessful) throw IOException("Image request failed: ${response.code}")
            val body = response.body
            val length = body.contentLength()
            if (length > GraphClient.MAX_CONTENT_BYTES) throw IOException("Image too large")
            val source = body.source()
            val buffer = Buffer()
            while (buffer.size <= GraphClient.MAX_CONTENT_BYTES) {
                if (source.read(buffer, 8192) == -1L) break
            }
            if (buffer.size > GraphClient.MAX_CONTENT_BYTES) throw IOException("Image too large")
            buffer.readByteArray() to body.contentType()?.let { "${it.type}/${it.subtype}" }
        }
    }

    class Factory(private val graph: GraphApi, private val anonymous: OkHttpClient) : Fetcher.Factory<ChatImageRequest> {
        override fun create(data: ChatImageRequest, options: Options, imageLoader: ImageLoader): Fetcher =
            ChatImageFetcher(data, options, graph, anonymous)
    }
}

object ChatImages {
    /** [anonymous] must not carry credentials (see [anonymousClient]). */
    fun createLoader(context: Context, graph: GraphApi, anonymous: OkHttpClient): ImageLoader =
        ImageLoader.Builder(context)
            .components {
                add(Keyer<ChatImageRequest> { data, _ -> data.url })
                add(ChatImageFetcher.Factory(graph, anonymous))
            }
            .build()

    /** A client with no interceptors and no credentials for images outside Graph; it follows https redirects only. */
    fun anonymousClient(): OkHttpClient = OkHttpClient.Builder()
        .followRedirects(true)
        .followSslRedirects(false)
        .connectTimeout(15, TimeUnit.SECONDS)
        .readTimeout(30, TimeUnit.SECONDS)
        .build()
}
