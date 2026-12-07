package com.teamsfast.app

import com.teamsfast.app.devpreview.DevPreviewSupport
import com.teamsfast.graph.GraphClient
import com.teamsfast.graph.GraphMapper
import com.teamsfast.graph.GraphTransport
import java.time.Instant
import kotlinx.coroutines.test.runTest
import okhttp3.OkHttpClient
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/** The synthetic Graph runs through the real transport, client and mapper. */
class DevPreviewPipelineTest {
    private val now = Instant.parse("2026-12-04T05:00:00Z")
    private val client = GraphClient(
        GraphTransport(
            OkHttpClient.Builder().followRedirects(false).addInterceptor(DevPreviewSupport.fakeGraph { now }).build(),
            DevPreviewSupport.tokens,
        ),
    )

    @Test
    fun serves_thirty_chats_over_two_pages_with_vietnamese_names() = runTest {
        val first = client.listChats()
        assertEquals(20, first.items.size)
        assertTrue(first.nextLink != null)
        val all = client.listAllChats()
        assertEquals(30, all.size)
        val chats = all.map { GraphMapper.toChat(it) }
        val titles = chats.map { it.displayTitle(DevPreviewSupport.MY_ID) }
        assertTrue(titles.any { it.contains("Nguyễn Thị Lan") })
        assertTrue(titles.any { it.contains("Dự án Alpha") })
        assertTrue(chats.count { it.isUnread(DevPreviewSupport.MY_ID) } in 4..10)
        assertTrue(chats.all { it.lastMessagePreview?.contains('<') == false })
    }

    @Test
    fun serves_the_profile() = runTest {
        assertEquals(DevPreviewSupport.MY_NAME, client.getMe().displayName)
    }
}
