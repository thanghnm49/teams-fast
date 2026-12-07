package com.teamsfast.core

import com.teamsfast.core.model.MessageReaction
import com.teamsfast.core.model.PeopleDirectory
import com.teamsfast.core.model.ReactionSummary
import com.teamsfast.core.text.TextFold
import com.teamsfast.core.ui.BottomPinTracker
import com.teamsfast.core.ui.PinAction
import com.teamsfast.core.ui.ReadMarkPolicy
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import org.junit.Assert.assertEquals
import org.junit.Test
import org.junit.runner.RunWith
import org.junit.runners.Parameterized

/** Every case of mobile/fixtures/reaction-summary.json. */
@RunWith(Parameterized::class)
class ReactionSummaryFixtureTest(private val case: FixtureCase) {
    companion object {
        @JvmStatic
        @Parameterized.Parameters(name = "{0}")
        fun cases(): List<FixtureCase> = Fixtures.cases("reaction-summary")
    }

    @Test
    fun matches_desktop_output() {
        val myUserId = case.input["myUserId"].str()
        val people = PeopleDirectory()
        for (p in case.input["people"].arr()) people.add(p.obj()["id"].str(), p.obj()["name"].str())
        val reactions = case.input["reactions"].arr().map {
            val o = it.obj()
            MessageReaction(o["reactionType"].str()!!, o["userId"].str(), o["displayName"].str(), null, o["reactionName"].str(), o["contentUrl"].str())
        }
        val chips = ReactionSummary.build(reactions, myUserId, people)
        val actual = buildJsonObject {
            put(
                "chips",
                JsonArray(
                    chips.map { c ->
                        buildJsonObject {
                            put("key", c.key); put("emoji", c.emoji); put("reactionType", c.reactionType); put("count", c.count)
                            put("isMine", c.isMine); put("isCustom", c.isCustom); put("contentUrl", jstr(c.contentUrl))
                            put("names", JsonArray(c.names.map(::JsonPrimitive))); put("tooltip", c.tooltip); put("accessibleName", c.accessibleName)
                        }
                    },
                ),
            )
            put("unresolvedUserIds", JsonArray(ReactionSummary.unresolvedUserIds(reactions, myUserId, people).map(::JsonPrimitive)))
        }
        assertEquals(case.name, case.expected, actual)
    }
}

/** Every case of mobile/fixtures/read-mark-policy.json. */
@RunWith(Parameterized::class)
class ReadMarkPolicyFixtureTest(private val case: FixtureCase) {
    companion object {
        @JvmStatic
        @Parameterized.Parameters(name = "{0}")
        fun cases(): List<FixtureCase> = Fixtures.cases("read-mark-policy")
    }

    @Test
    fun matches_desktop_output() {
        if (case.input["query"].str() == "debounceMilliseconds") {
            assertEquals(case.expected["value"].int()!!.toLong(), ReadMarkPolicy.DEBOUNCE_MILLIS)
        } else {
            val actual = ReadMarkPolicy.shouldMarkRead(
                case.input["windowForeground"].bool()!!, case.input["pinnedToBottom"].bool()!!, case.input["hasUnseenFromOthers"].bool()!!,
            )
            assertEquals(case.name, case.expected["shouldMarkRead"].bool(), actual)
        }
    }
}

/** Every case of mobile/fixtures/bottom-pin-tracker.json. */
@RunWith(Parameterized::class)
class BottomPinTrackerFixtureTest(private val case: FixtureCase) {
    companion object {
        @JvmStatic
        @Parameterized.Parameters(name = "{0}")
        fun cases(): List<FixtureCase> = Fixtures.cases("bottom-pin-tracker")
    }

    @Test
    fun matches_desktop_output() {
        assertEquals(case.input["bottomTolerance"].dbl()!!, BottomPinTracker.BOTTOM_TOLERANCE, 0.0)
        val tracker = BottomPinTracker()
        assertEquals(case.expected["initialPinned"].bool(), tracker.isPinned)
        val expectedSteps = case.expected["afterEachStep"].arr()
        val steps = case.input["steps"].arr()
        assertEquals(steps.size, expectedSteps.size)
        for ((i, step) in steps.withIndex()) {
            val s = step.obj()
            var action: PinAction? = null
            var restore: Boolean? = null
            val op = s["op"].str()
            when (op) {
                "reset" -> tracker.reset()
                "userScrollIntent" -> tracker.onUserScrollIntent()
                "clearUserScrollIntent" -> tracker.clearUserScrollIntent()
                "setDragging" -> tracker.setDragging(s["dragging"].bool()!!)
                "scroll" -> action = tracker.onScroll(
                    s["offset"].dbl()!!, s["scrollableHeight"].dbl()!!, s["verticalChange"].dbl()!!, s["extentChange"].dbl()!!, s["viewportChange"].dbl()!!,
                )
                "requestEnd" -> action = tracker.requestEnd(s["fromMe"].bool()!!)
                "jumpToLatest" -> action = tracker.jumpToLatest()
                "beginAnchor" -> tracker.beginAnchor()
                "endAnchor" -> restore = tracker.endAnchor(s["rowsAddedAbove"].int()!!)
                else -> error("unknown op $op")
            }
            val actual = buildJsonObject {
                put("action", jstr(action?.name))
                put("restore", restore?.let(::JsonPrimitive) ?: JsonNull)
                put("isPinned", tracker.isPinned)
                put("isAnchoring", tracker.isAnchoring)
            }
            assertEquals("${case.name} step $i ($op)", expectedSteps[i].obj(), actual)
        }
    }
}

/** Every case of mobile/fixtures/text-fold.json (bonus: used by the @mention picker and people search). */
@RunWith(Parameterized::class)
class TextFoldFixtureTest(private val case: FixtureCase) {
    companion object {
        @JvmStatic
        @Parameterized.Parameters(name = "{0}")
        fun cases(): List<FixtureCase> = Fixtures.cases("text-fold")
    }

    @Test
    fun matches_desktop_output() {
        val actual: JsonObject = buildJsonObject { put("folded", TextFold.fold(case.input["text"].str()!!)) }
        assertEquals(case.name, case.expected, actual)
    }
}
