package org.maccoss.dailydocket.sync

import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonArray
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.put
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response
import java.io.IOException
import java.util.concurrent.TimeUnit

/**
 * The data repository through GitHub's git database API, with a fine-grained token that can reach
 * only that repository.
 *
 * Why the git database API rather than the simpler contents API (one PUT per file): a contents PUT
 * is a commit per file, so ticking off five tasks would be five commits, where the desktop makes
 * one. And moving the branch with force=false refuses the update when someone pushed meanwhile,
 * which is the check the conflict rules need.
 */
class GitHubClient(
    private val repository: String,
    private val branch: String,
    private val token: String,
    private val baseUrl: String = "https://api.github.com",
    private val http: OkHttpClient = defaultHttp,
) : RemoteRepo {
    private val json = Json { ignoreUnknownKeys = true }

    override suspend fun head(): Head {
        val ref = getJson("/repos/$repository/git/ref/heads/$branch")
        val commit = ref.obj("object").str("sha")
        val tree = getJson("/repos/$repository/git/commits/$commit").obj("tree").str("sha")
        return Head(commit, tree)
    }

    override suspend fun tree(sha: String): List<TreeEntry> =
        getJson("/repos/$repository/git/trees/$sha")["tree"]!!.jsonArray.map {
            val e = it.jsonObject
            TreeEntry(e.str("path"), e.str("type"), e.str("sha"))
        }

    override suspend fun blob(sha: String): String =
        call(request("/repos/$repository/git/blobs/$sha").header("Accept", "application/vnd.github.raw+json").get().build()) { it.body!!.string() }

    override suspend fun commit(parent: Head, changes: List<FileChange>, message: String): String? {
        val tree = postJson("/repos/$repository/git/trees", buildJsonObject {
            put("base_tree", parent.tree)
            put("tree", buildJsonArray {
                for (c in changes) {
                    add(buildJsonObject {
                        put("path", c.path)
                        put("mode", "100644")
                        put("type", "blob")
                        // A null sha is how the API removes a file; content writes one.
                        if (c.content == null) put("sha", JsonNull) else put("content", c.content)
                    })
                }
            })
        }).str("sha")
        val commit = postJson("/repos/$repository/git/commits", buildJsonObject {
            put("message", message)
            put("tree", tree)
            put("parents", JsonArray(listOf(JsonPrimitive(parent.commit))))
        }).str("sha")

        val body = buildJsonObject { put("sha", commit); put("force", false) }.toString().toRequestBody(jsonType)
        return call(request("/repos/$repository/git/refs/heads/$branch").patch(body).build(), allow = setOf(422)) {
            when {
                it.code != 422 -> commit
                // The branch moved since head(): pull and try again. The commit made above is left
                // unreferenced, and GitHub collects it.
                (it.body?.string() ?: "").contains("fast forward", ignoreCase = true) -> null
                // Any other refusal (a protected branch, say) would fail the same way every retry.
                else -> throw SyncProblem("GitHub would not move the $branch branch of $repository to the phone's commit. Check the branch's protection rules.")
            }
        }
    }

    private suspend fun getJson(path: String): JsonObject =
        call(request(path).get().build()) { json.parseToJsonElement(it.body!!.string()).jsonObject }

    private suspend fun postJson(path: String, body: JsonObject): JsonObject =
        call(request(path).post(body.toString().toRequestBody(jsonType)).build()) { json.parseToJsonElement(it.body!!.string()).jsonObject }

    private fun request(path: String): Request.Builder = Request.Builder()
        .url(baseUrl + path)
        .header("Authorization", "Bearer $token")
        .header("Accept", "application/vnd.github+json")
        .header("X-GitHub-Api-Version", "2022-11-28")
        .header("User-Agent", "DailyDocket-Android")

    private suspend fun <T> call(request: Request, allow: Set<Int> = emptySet(), read: (Response) -> T): T = withContext(Dispatchers.IO) {
        val response = try {
            http.newCall(request).execute()
        } catch (e: IOException) {
            throw SyncProblem("Could not reach GitHub. Your changes are saved on this phone and will be sent when it is back online.", retryable = true)
        }
        response.use {
            if (it.isSuccessful || it.code in allow) read(it) else throw problem(it)
        }
    }

    private fun problem(r: Response): SyncProblem = when {
        r.code == 401 -> SyncProblem("GitHub did not accept the access token; it may have expired. Make a new one and enter it in Settings.")
        r.code == 429 || (r.code == 403 && isRateLimit(r)) ->
            SyncProblem("GitHub asked the phone to slow down for a while. It will try again later.", retryable = true)
        r.code == 403 -> SyncProblem("The access token cannot write to $repository. Give it Contents: Read and write on that repository.")
        r.code == 404 -> SyncProblem("GitHub found no repository $repository with a $branch branch that this token can open. Check the name in Settings, and that the token includes the repository.")
        r.code == 409 -> SyncProblem("$repository is empty. Set it up from the desktop app first.")
        r.code >= 500 -> SyncProblem("GitHub had a problem (${r.code}). The phone will try again.", retryable = true)
        else -> SyncProblem("GitHub refused the request (${r.code}).")
    }

    /**
     * GitHub answers 403 both for a token that lacks access and for its rate limits; only the
     * second passes by itself, so it must not send the user off to replace a working token.
     */
    private fun isRateLimit(r: Response): Boolean =
        r.header("x-ratelimit-remaining") == "0" ||
            r.header("retry-after") != null ||
            (r.peekBody(4096).string()).contains("rate limit", ignoreCase = true)

    private fun JsonObject.obj(key: String): JsonObject = this[key]!!.jsonObject

    private fun JsonObject.str(key: String): String = (this[key] as JsonElement).jsonPrimitive.content

    companion object {
        private val jsonType = "application/json".toMediaType()

        private val defaultHttp: OkHttpClient = OkHttpClient.Builder()
            .connectTimeout(20, TimeUnit.SECONDS)
            .readTimeout(30, TimeUnit.SECONDS)
            .build()
    }
}
