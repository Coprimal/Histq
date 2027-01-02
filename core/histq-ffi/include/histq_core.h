/*
 * The C interface of Histq's shared core, for Swift and .NET. 64-bit little-endian only.
 *
 * MESSAGES. A message is a JSON object plus a section of raw bytes. File contents and git output never go into the
 * JSON: a byte field there is [offset, length] and points into the byte section. A request names what it wants with its
 * only key:
 *
 *   {"git.run": GIT}        final: {"exit_code":0,"stdout":[0,12],"stderr_tail":""}
 *   {"git.stream": GIT}     items: {"lines":3} and LINES, up to 64 KB each, or one longer line; output waits at most
 *                                  5 ms for more to join it
 *                           final: {"exit_code":0,"stderr_tail":""}
 *   {"log.read": ...} and four more read a log or lay it out, and three ask about many commits, see THE LOG
 *   {"status.read": ...} and eight more read refs, worktrees, file histories, blames and so on, see THE READERS
 *   {"submodules.list": ...} and three more read submodules, see SUBMODULES in THE READERS
 *   {"diff.read": ...} and three more read diffs, {"patch.apply": ...} applies some lines of one, and
 *   {"patch_file.commits": ...} and four more write, list and preview patch files, see DIFFS AND PATCHES
 *   {"merge.source": ...}           final: the versions of a file in conflict, see MERGES
 *   {"repo_state.read": ...}        final: what the repository is in the middle of, see OPERATIONS
 *   {"ops.stage": ...} and twelve more stage, commit, check out and change branches and tags, see OPERATIONS
 *   {"ops.discard": ...} and two more throw changes away, see OPERATIONS
 *   {"ops.stash_push": ...} and seven more stash, apply patches and rebase interactively, see OPERATIONS
 *   {"ops.resolve": ...} and three more write files and optimize, {"worktree.add": ...} and two more change
 *                                   worktrees, see OPERATIONS
 *   {"fetch.all": ...} and seven more fetch, {"pull.run": ...} and one more pull, {"remote_tags.read": ...} and one
 *                                   more list the tags of a remote, and {"push.branch": ...} and four more push, see
 *                                   OPERATIONS
 *   {"submodule.update": ...} and six more change submodules, see OPERATIONS
 *   {"clone.run": ...}      items: as those of "git.stream", see OPERATIONS
 *   {"init.run": ...}               makes a repository, and {"demo.create": ...} that of the tour, see OPERATIONS
 *   {"undo.load": ...}              final: the history, and {"undo.step": ...} undoes or redoes, see UNDO
 *   {"search.add_log": ...}         also for hc_call, see THE COMMIT SEARCH
 *   {"paths.first_link_in": ...}    final: {"link":null}, see PATH GUARDS
 *   {"lane.wait": {"ticket": 9}}    final: {}, see THE WRITE LANE
 *   {"hostkey.scan": SCAN}          final: {"keys":[HOST_KEY]}, see HOST KEYS
 *   {"ssh_key.generate": KEYGEN}    final: {"exit_code":0,"stderr_tail":""}, see NEW SSH KEYS
 *   {"git.find": FIND}              final: {"path":"/usr/bin/git","version":[2,39,5]}, see FINDING GIT
 *   {"login_shell.path": {"env": {...}}}    final: {"path":"/usr/bin:/bin"}, see THE LOGIN SHELL
 *   {"hosting.call": ...} asks a code host, {"hosting.device.start": ...} and two more sign in to one, and
 *                                   {"hosting.load": ...} runs what several ops wait for, see HOSTING
 *
 *   GIT = {"program": "/usr/bin/git", "args": ["status"], "cwd": "/repo",
 *          "env": {"PATH": "/usr/bin"},        the complete environment, nothing is inherited
 *          "stop_mode": "interrupt" | "kill_tree",    how a cancel or timeout stops git; no "interrupt" on Windows
 *          "stdin": [0, 5],                    optional
 *          "timeout_ms": 5000,                 optional
 *          "allowed_exit_codes": [0, 1],       optional, [0] when left out
 *          "guard": 7,                         optional: checks the repository before each git, see THE GUARD
 *          "report_start": true,               optional: ask the host "process_started" first
 *          "report_finish": true,              optional: FINISHED is the last item
 *          "max_stdout_bytes": 1000000,        optional, only for "git.run": over it git is stopped, and the op fails
 *                                              with "stdout_too_large"
 *          "delimiter": 0,                     optional, only for "git.stream": the byte that ends a line of stdout,
 *                                              10 when left out
 *          "max_line_bytes": 4096}             optional, only for "git.stream": how much of a line of stdout is sent,
 *                                              4 GB when left out
 *          "program" and "cwd" must be absolute paths.
 *          "env" is also what keeps a downloaded repository from running its own programs. For a read, send the whole
 *          read environment ("git_env.build": core.fsmonitor=false, core.hooksPath=/dev/null, no external diff,
 *          no filter or diff driver, no transport): "git.run" and "git.stream" add nothing to it.
 *          For the ops of THE LOG, THE READERS, DIFFS AND PATCHES, MERGES, OPERATIONS, UNDO and THE GIT ENVIRONMENT the
 *          args come before the verb, for -c options, "stdin" is refused like the options of "git.run" and
 *          "git.stream", and the rest counts for each git that the op runs.
 *          Without "stdin" git reads an empty one.
 *
 *   LINES = { u32 length | u8 source: 0 stdout, 1 stderr | u8 1 when cut, else 0 | u16 0 | the line }[...], as many as
 *           the JSON says, little-endian, without padding between them, and without their ends. In the order they
 *           arrived, over both streams.
 *           stdout ends a line at "delimiter" and keeps empty ones. A line over "max_line_bytes" comes at once as its
 *           first "max_line_bytes" bytes, marked as cut, and its rest is dropped. stderr ends a line at \n and at \r;
 *           empty lines and those over 64 KB are dropped. A last line without an end comes too, also when git failed.
 *           After a cancel no more lines come.
 *           These are git's own bytes, not always UTF-8, and nothing is taken out of them: a line of stderr can hold a
 *           URL with a password. Redact it before it is shown or logged.
 *
 *   FINISHED = {"finished":{"verb":"status","ms":12.3,"folder":"repo","exit_code":0,"signal":null}}
 *           Once for every git that ran, in the order they ended, right before the final event: also after a failure, a
 *           cancel or a timeout, but not with "launch_failed" or "refused_place", or for a cancel before the start.
 *           "verb" is the first argument behind git's own options and the only one that is told; "ms" the time from the
 *           start to the end; "folder" the last part of "cwd", "-" for a root; "exit_code" 128 + "signal" when a signal
 *           ended git, else "signal" is null.
 *
 *   {"git.classify": {"stderr_tail": "...", "stdout_tail": "..."}}            only for hc_call
 *                           reply: {"class":"auth"}, a CLASS, for a git that did not run here
 *
 *   The calls on text (syntax colours, fuzzy ranking, folding) stand further down, at TEXT CALLS, those on the
 *   comments of a code host at MARKDOWN, those on tabs, shortcuts, tab icons and co-authors at MODEL CALLS, those on
 *   workspace files at WORKSPACE FILES, those that build an "env" at THE GIT ENVIRONMENT, those on the log and its graph
 *   at THE LOG and THE GRAPH, those on other output of git at THE READERS, those on diffs at DIFFS AND PATCHES, the one
 *   on merges at MERGES, those that find commits at THE COMMIT SEARCH, those on the paths of a worktree at PATH GUARDS,
 *   those on a file in the editor at EDITABLE FILES, those on files in conflict, ignore patterns, and the paths and URLs
 *   of worktrees and submodules at OPERATIONS, and the one on the undo history at UNDO.
 *
 * An unknown key is an error, so a misspelled option cannot go unnoticed.
 *
 * ERRORS. {"kind":"...","fields":{...}}. The kinds: "cancelled", "timeout", "launch_failed" {message},
 * "host_failed" {cause}, "refused_place" {file, place} (see THE GUARD),
 * "git_failed" {class, exit_code, signal, stderr_tail}, "stdout_too_large" {limit, exit_code},
 * "invalid_message" {line, column} or {field}, "too_large", "no_handle", "no_host", "panic" {at}, those of
 * WORKSPACE FILES, THE GIT ENVIRONMENT, THE LOG, DIFFS AND PATCHES, MERGES, PATH GUARDS, EDITABLE FILES, OPERATIONS,
 * HOST KEYS, NEW SSH KEYS, FINDING GIT and HOSTING, and any kind the host itself answers with.
 * The answer to "process_started" is different: "no_host" or the host's own kind is then the cause of a "host_failed".
 *
 *   CLASS = "host_key" | "index_lock" | "non_fast_forward" | "conflict" | "auth" | "other"
 *           What git ran into, read from the last 8 KB of both streams. The end of stdout stays in the core.
 *   "exit_code" is 128 + "signal" when a signal ended git; else "signal" is null, on Windows always.
 *   "stderr_tail", here and in a result, is the last 8 KB of stderr without the user part of every URL. When stderr
 *   filled them, its first line is left out: it can be the rest of such a URL. It is still git's own text, which may
 *   quote its arguments, and tokens outside of URLs are the host's to redact.
 *
 * The core itself never puts an argument, an environment value or stdin into an error; a wrong path or option is named
 * by its field. Only "git.find" names the path of a git that does not run, "refused_place" a file of a repository with
 * a path that it holds, and "path_inside_link" and the errors of OPERATIONS the path that they are about.
 *
 * THREADS. Every function may be called from any thread, also from inside a callback. The core holds no lock while a
 * callback runs. A callback must not throw, unwind or longjmp into the core. Never unload the library.
 *
 * MEMORY. What the host passes in is read only during the call. What a callback gets is valid only until it returns:
 * copy it. The host frees only what hc_call wrote (hc_free) and the handles it was given (hc_release): versions of a
 * log, graphs, first-parent lines, commit searches, driver caches, guards, lanes, tickets, refreshers and clients.
 */
#ifndef HISTQ_CORE_H
#define HISTQ_CORE_H

#include <stddef.h>
#include <stdint.h>

#if defined(__clang__)
#pragma clang assume_nonnull begin
#define HC_NULLABLE _Nullable
/* Without it a callback written in main-actor code belongs to the main actor in Swift 6, and traps on our threads. */
#define HC_SENDABLE __attribute__((swift_attr("@Sendable")))
#else
#define HC_NULLABLE
#define HC_SENDABLE
#endif

/* Once an app has shipped with the core, changes with every incompatible change of this file. Compare it with
 * hc_abi_version() before any other call. */
#define HC_ABI_VERSION 1

/* What a function returns. */
#define HC_OK 0
/* hc_call: the reply holds the error. hc_log_rows: a bug in the core. */
#define HC_FAILED 1
/* A null, misaligned or repeated argument. */
#define HC_BAD_ARGUMENT 2
/* A handle that is unknown, released or of another type. */
#define HC_NO_HANDLE 3
#define HC_BUFFER_TOO_SMALL 4
/* The window passes 4 GB: ask for fewer rows. */
#define HC_TOO_LARGE 5

/* The kinds of events. An op has any number of items and then exactly one of the other two. */
#define HC_EVENT_ITEM 0
#define HC_EVENT_DONE 1
/* The message is an error. */
#define HC_EVENT_FAILED 2

typedef struct hc_message {
    const uint8_t *HC_NULLABLE json; /* UTF-8, no terminating zero. A null pointer only with length 0. */
    size_t json_len;
    const uint8_t *HC_NULLABLE bytes; /* A null pointer only with length 0. */
    size_t bytes_len;
} hc_message;

uint32_t hc_abi_version(void);

/* {"hash":"...","clean":"...","rustc":"...","profile":"release"} with a terminating zero. The first three are "dev" in a
 * build without the build script; "profile" is "debug" or "release". Static memory: never free it. */
const char *hc_build_info(void);

/* Runs a short request on this thread. Writes to `reply`, which the host frees with hc_free: with HC_OK the answer,
 * with HC_FAILED the error. The old contents of `reply` are overwritten, not freed. A null `reply` gives
 * HC_BAD_ARGUMENT and nothing runs. */
int32_t hc_call(const hc_message *request, hc_message *reply);

/*
 * TEXT CALLS, all for hc_call, which cannot be cancelled: look at your cancel flag before and after. The longest is a
 * "syntax.text" of a whole text, about 5 ms for 2 MB of code on an M-series Mac.
 *
 *   {"syntax.languages": {}}
 *       reply: {"languages":["Swift",...]}, every language in display order. The names are also the ids below.
 *   {"syntax.language": {"path": "src/a.swift", "rules": RULES}}
 *       reply: {"language":"Swift"}, or {"language":null} for plain text
 *   {"syntax.scan": {"language": "Swift", "rules": RULES}}
 *       The tokens of any number of lines, one after another. The JSON never changes for a language, so build it once.
 *       bytes: u64 state | u32 line count | u32 length[line count] | the text of all lines, without line breaks
 *       reply: no JSON
 *              u64 state[line count] | u32 token count[line count] | token[...], those of the first line first
 *   {"syntax.text": {"language": "Swift", "rules": RULES, "start": 0, "state": 0, "old": OLD}}
 *       The runs of a text from the start of a line to its end. "start" and "state" are 0 when left out, for the first
 *       line. Without "old": all lines. With it, after an edit: to the first line that starts as an old one did.
 *       bytes: u64 state[lines] | u32 start[lines] of the old lines, then the text from "start" on
 *       reply: {"lines":1,"runs":2,"end":12,"kept":2}
 *              u64 state[lines] | u32 start[lines] of the lines scanned, then run[runs]
 *              The runs cover "start" to "end". "kept" is the first of the old lines sent that follow the scanned ones,
 *              all moved by the change of length; null when the scan went to the end of the text.
 *   {"fuzzy.rank": {"query": "chk dev", "limit": 200, "rules": RULES}}
 *       The rows that every word of the query hits, the best first.
 *       bytes, for each row: u32 text count, and for each text: u32 length in bytes, lowercase UTF-8
 *       reply: no JSON; u32 row[...], at most "limit"
 *   {"fuzzy.score": {"word": "chk", "text": "checkout", "rules": RULES}}
 *       Both lowercase. reply: {"score":2}, higher is better, or {"score":null} for no hit
 *   {"fuzzy.keywords": {"query": "Chk  dev", "rules": RULES}}
 *       reply: {"keywords":["chk","dev"]}, none for an empty query
 *   {"text.fold": {"text": "Café", "rules": RULES}}
 *       reply: {"text":"cafe"}, without case and diacritics, as THE COMMIT SEARCH folds messages and queries before it
 *       joins their separators. "canonical" does what Foundation's folding does, "ordinal" what the C# app did.
 *
 *   RULES = "canonical" | "ordinal"    Compares text as Swift's String or as .NET does (TextRules in histq-core). In the
 *                                      scanner it matters only for a Kelvin sign and half a surrogate pair.
 *   OLD = {"lines": 4,        how many old lines are sent
 *          "length": 17,      of the old text
 *          "unchanged": 10,   the units at the end of both texts that are the same
 *          "max_runs": 128}   optional: with more runs than this the scan goes on to the text's end
 *       Send the old lines from the one before the changed line on, or from the changed line when that is the first.
 *
 *   A text can be cut to save the copy, at an old line's start behind the change. Then "length" and "unchanged" count
 *   only up to the cut, and the last old line to send is the one that starts there. Send the whole text when "kept"
 *   comes back null.
 *
 * Text is UTF-16LE except in the ranking, and every length, start and end counts its units. Numbers are little-endian and
 * without padding, so read those behind an odd count of 4 bytes unaligned.
 *
 *   state   what is open at the end of a line, as a number to keep and to give back, valid only for its language; 0:
 *           nothing, as at the start of a text
 *   token   u32 start in its line | u32 length | u32 kind: 0 keyword, 1 string, 2 number, 3 comment, 4 type,
 *           5 punctuation; what lies between tokens is plain
 *   run     u32 start in the text | u32 length | u32 kind, as for a token or 6 plain; no gaps
 */

/*
 * MARKDOWN: a comment or a description from a code host that sends no HTML of its own. All for hc_call. Texts are UTF-8.
 *
 *   {"markdown.html": {"text": [0,120], "mentions_at": "https://gitlab.com", "origin": "https://gitlab.com",
 *                      "suggestions_from": [[120,9],null]}}
 *       The HTML for the body of a page, as GFM has it, but a bare URL is no link. The text may be hostile: everything
 *       from it is escaped, raw HTML shows as text, a link keeps its anchor only to http, https and mailto, an image only
 *       from https, and there is no script, style or event handler. What nests deeper than 100 levels shows as its
 *       escaped source, <p class="plain">.
 *       All but "text" can be left out, and "mentions_at" and "origin" can be null. "mentions_at": a web root under which
 *       each @name links to that user's page, as <a class="mention">. "origin": what a link to "/path" is joined to;
 *       without it such a link is only text.
 *       "suggestions_from": the text that each suggested change replaces, or null, in the order of the text. Such a
 *       change, a fenced block "suggestion" or "suggestion:-N+M", is a <div class="suggestion"> with a
 *       <div class="suggestion-head"> and for each line a <div class="del"> or <div class="add">.
 *       reply: no JSON; the HTML as the byte section
 *   {"markdown.suggestions": {}}              bytes: the text
 *       reply: {"suggestions":[{"above":1,"below":0,"lines":["let a = 1"]}]}, the suggested changes, each with how many
 *       lines it replaces above and below that of the comment
 *   {"markdown.removing_suggestions": {}}     bytes: the text
 *       reply: no JSON; the text without the lines of its suggested changes, every other line as it was
 */

/*
 * MODEL CALLS, all for hc_call and all short. A byte section holds u32 numbers, little-endian and without gaps.
 *
 * TABS. The host numbers the ids, the repos and the groups of its tabs, equal ones (by its own equality) alike, each
 * kind on its own and from 0. The JSON of a call never changes, and the replies have none.
 *
 *   TAB = u32 id | u32 repo | u32 group | u32 flags: 1 pinned, 2 archived. A repo or group of 0xFFFFFFFF: none.
 *   ORDER = { u32 tab | u32 group | u32 pinned }[...], the new order. "tab" is a position in the request. A tab of the
 *           request can come twice, when several tabs are archived and the first of them has no repo.
 *   DRAG = u32 kind: 0 tab, 1 box (all tabs of a repo), 2 group | u32 id, repo or group | u32 the group it goes into
 *
 *   {"tabs.normalized": {}}     bytes: TAB[...]                       reply: ORDER
 *   {"tabs.segments": {}}       bytes: TAB[...], normalized           reply: { u32 group | u32 count }[...]
 *       What the tab bar draws, from left to right: "count" tabs, a box when they are two or more. Neighbours with the
 *       same group are the parts of one group.
 *   {"tabs.destinations": {}}   bytes: DRAG | TAB[...]                reply: u32 index[...]
 *       Where the drag may end: the place of its first tab in the new order. Send the tabs normalized.
 *   {"tabs.move": {}}           bytes: DRAG | i64 index | TAB[...]    reply: ORDER, normalized
 *       To one of those places; any other index moves nothing.
 *   {"tabs.archive": {}}        bytes: TAB[...]                       reply: u32 tab[...]
 *       The positions of the tabs in the archive; none without an archived tab.
 *
 * SHORTCUTS. TABLE = "macos" | "windows" | "linux" picks the modifiers, keys, titles and rules, on any system.
 *
 *   COMBO = {"modifiers":3,"stored":"$@n","display":"Ctrl+Shift+N","key":"n"}
 *           modifiers: 1 Command (Ctrl in the other tables), 2 Shift, 4 Option (Alt), 8 Control (only "macos")
 *           stored: the form in the preferences. Two combos are the same when modifiers and key are.
 *   KEY = {"modifiers": 3, "key": "n"}
 *   OVERRIDE = {"stored":["$@n"],"combos":[COMBO]}, the keys of a command that has no longer its defaults
 *
 *   {"shortcuts.catalog": {"table": TABLE}}
 *       Everything that never changes, so ask once. The groups and commands are in display order.
 *       reply: {"groups":[{"id":"app","title":"App"}],
 *               "commands":[{"id":"keyboardShortcuts","title":"Keyboard Shortcuts","group":"app",
 *                            "scope":"global" | "table" | "context","defaults":[COMBO]}],
 *               "reserved":[COMBO]}
 *   {"shortcuts.parse": {"table": TABLE, "stored": "$@n"}}     reply: {"combo":COMBO}, or {"combo":null}
 *   {"shortcuts.key": {"table": TABLE, "combo": KEY}}          reply: as above
 *       The combo of a key event: its character in lowercase, or a name such as "return" or "f5". Shift goes when the
 *       character has no uppercase. null for anything else, such as "K" or "ab".
 *   {"shortcuts.load": {"table": TABLE, "overrides": {"push": ["$@p"]}}}
 *       The overrides from the preferences; null is fine for a list and in one.
 *       reply: {"overrides":{"push":OVERRIDE}}, only those that count
 *   {"shortcuts.set": {"table": TABLE, "command": "push", "combos": [KEY]}}
 *       reply: {"override":OVERRIDE}, or {"override":null} when the command goes back to (or keeps) its defaults
 *   {"shortcuts.refusal": {"table": TABLE, "command": "push", "combo": KEY}}
 *       reply: {"refusal":"Add ... to this key."}, or {"refusal":null} when the command may have the key
 *   {"shortcuts.conflict": {"table": TABLE, "command": "push", "combo": KEY, "overrides": {"pull": ["$@p"]}}}
 *       "overrides" are the "stored" lists the host keeps.
 *       reply: {"command":"pull"}, another command that has the key, or {"command":null}
 *
 *   Except for "shortcuts.key", a KEY comes from a COMBO. Anything else is an "invalid_message".
 *
 * TAB ICONS. An uploaded image is a file named after its hash, and "icon:" and that name is its reference. The
 * files and the SVG documents are the host's.
 *
 *   {"icons.rules": {}}
 *       reply: {"max_bytes":524288,"min_side":16,"max_side":512,"prefix":"icon:",
 *               "bitmap_extensions":["png","jpg","webp"],"svg_extension":"svg"}
 *   {"icons.file_name": {}}    bytes: a reference, UTF-8    reply: no JSON; the file name, or nothing
 *   {"icons.sniff": {}}        bytes: the whole file; type and size come from its header, nothing is decoded
 *       reply: {"bitmap":{"extension":"png","width":64,"height":64},"problem":null}
 *       "bitmap" is null for a file that is no such image, "problem" is a PROBLEM or null; with "size_out_of_range"
 *       both are there.
 *   {"icons.message": PROBLEM} reply: {"message":"The image could not be read."}
 *
 *   PROBLEM = "unsupported_type" | "unreadable" | {"too_large":{"bytes":600000}}
 *             | {"size_out_of_range":{"width":8,"height":513}}
 *
 * AUTHORS.
 *
 *   {"authors.agents": {}}
 *       The emails of AI coding agents. Nothing here ever changes, so ask once.
 *       reply: {"addresses":{"noreply@anthropic.com":"claude"},
 *               "github_suffix":"@users.noreply.github.com","github_logins":{"copilot":"copilot"}}
 *       An address before the suffix is a login, or an account number, "+" and a login. All are in lowercase.
 *   {"authors.co_authors": {"author_email": "a@b.c", "rules": "canonical" | "ordinal", "max_lines": 100,
 *                           "max_line_length": 1000}}
 *       bytes: the message of a commit without its subject, UTF-8
 *       Those that the "Co-authored-by: Name <email>" lines in its last paragraph name, in their order, each email once
 *       whatever its case, and never that of the author. "name" is the email for a line without one. "rules": how
 *       emails compare, as for TEXT CALLS. "max_lines", null for no limit: only the first ones of the paragraph are
 *       read. "max_line_length", in UTF-16 units, or null: a longer line is skipped.
 *       reply: {"co_authors":[{"name":"Ada","email":"ada@b.c"}]}
 */

/*
 * WORKSPACE FILES (*.histqws), all for hc_call. The core maps the paths in a file to those of this machine and back;
 * the host reads and writes the file. A file may come from someone else, so nothing in it is trusted.
 *
 *   FILE = {"version":1,"windows":[WINDOW],"repos":[REPO],"profiles":[PROFILE]}, the JSON of the file itself, whose
 *          names are in camel case
 *   WINDOW = {"id":UUID,"tabGroups":[{"id":UUID,"name":"Docs","color":2}],"tabs":[TAB],
 *             "closedTabGroups":[{"id":UUID,"name":"Old","color":0,"tabs":[TAB]}]}
 *   TAB = {"path":"../app","home":"~/git/app","profile":UUID | "none","alias":"App","emoji":"...","icon":"...",
 *          "pinned":true,"iconColor":2,"archived":true,"group":UUID}, {} for a Welcome tab
 *   REPO = {"path":"../app","home":"~/git/app","view":VIEW}
 *   LIVE_WINDOW = a WINDOW whose tabs are {"path":"/git/app",...,"tabGroup":UUID}: one absolute path, and as in
 *                 session.json the other name for the group
 *   VIEW and PROFILE are those of the app's own files. In all of them a key without a value is left out, never null.
 *
 *   {"workspace.read": {}}     bytes: the whole file
 *       reply: {"file":FILE,"lossless":true}. "lossless" is false when the file has something that FILE lacks, as a newer
 *       build may write: never save it then. An id that comes twice is no longer there.
 *       The errors, which hold nothing else of the file: "undecodable", and "unsupported_version" {version}.
 *
 * The other three ask the host about the disk, and never look themselves (but for "macos", see PLACE):
 *
 *   {"workspace.resolve": {"file": FILE, "place": PLACE, "answers": ANSWERS}}
 *       done: {"windows":[LIVE_WINDOW],"views":{"/git/app":VIEW},"missing":["/git/gone"],"carried":{"/git/lost":REPO},
 *              "originals":{"/git/app":{"path":"../app","home":"~/git/app"}},"repo_order":["/git/app"],
 *              "profile_order":[UUID]}
 *       A tab or repo is at its "path" when that is a repository, else at its "home". "missing" are tabs that are at
 *       neither, "carried" such repos, "originals" the texts of all of them.
 *   {"workspace.build": {"live": LIVE, "place": PLACE, "answers": ANSWERS}}
 *       LIVE is what "workspace.resolve" gave, as it is now, without "missing" and with "profiles": [PROFILE].
 *       done: FILE, where every path with an original keeps its texts
 *   {"workspace.rebase": {"originals": {...}, "carried": {...}, "missing": [...], "place": PLACE, "answers": ANSWERS}}
 *       For a file that is saved at a new place, before "workspace.build".
 *       done: {"originals":{...},"carried":{...}}
 *
 *   PLACE = {"file": "/ws/team.histqws", "home": "/Users/me", "rules": "posix" | "macos" | "windows"}, both absolute.
 *           With "macos" paths compare as Swift's String does, and /private goes where Foundation drops it, which looks
 *           whether the rest of such a path exists. With "windows" case is ignored, and nothing is ever asked about a UNC
 *           or device path.
 *
 *   The reply is {"done":...} or {"needs":{"is_repository":["/git/app"],"real_path":[...],"link_target":[...]}}, paths
 *   to look up. Then call again with the same request and ALL answers so far:
 *   ANSWERS = {"is_repository": {"/git/app": true},
 *              "real_path": {"/git/app": "/data/app"},              all links followed, null when there is no such file
 *              "link_target": {"/ws/team.histqws": "../x.histqws"},  as the link holds it, null when it is none
 *              "is_last": true}
 *       At first {}, or only the link_target of "file" as PLACE has it, which saves a round when that is its standard
 *       form (never look one up for a UNC or device path). An answered question never comes again. With "is_last" the
 *       reply is always "done": what has no answer is then no repository, no file and no link.
 *       With that link_target a file behind no link takes no round of answers, or one or two when paths have to be looked
 *       up; each link of the file, up to 16, one more.
 */

/*
 * THE GIT ENVIRONMENT: the whole "env" of each git that runs for the user, that of the shell in a terminal, and which
 * command may carry an account's token.
 *
 * SECRETS. A request holds tokens. No reply, error or panic does: a reply names the variables that need one, and the
 * host puts it there. The ops of OPERATIONS that go to a remote do all of this themselves. A host never logs such a
 * request.
 *
 * For hc_call. None looks at the disk or runs anything:
 *
 *   {"git_env.base": {"inherited": {"PATH": "/usr/bin", ...}, "base_rules": SYSTEM, "path": "/usr/bin:/bin",
 *                     "home": "/Users/me", "user_folder": "/Users/me", "platform": PLATFORM}}
 *       What every other environment starts from: PATH, HOME and the few variables that git and its helpers need of
 *       "inherited", the environment of the app.
 *       "path": null for the inherited PATH. With "windows" the "git_folder" is added at its end, unless it is there.
 *       "home": null for USERPROFILE with "windows", and for "user_folder", what the system says, when there is none.
 *       reply: {"env":{...}}
 *   {"git_env.build": {"profile": PROFILE, "base": {...}, "access": ACCESS, "credentials": [CREDENTIAL],
 *                      "platform": PLATFORM}}
 *       "base" with the profile, or null for the user's own config, and with what "access" needs. The config entries
 *       come after those of "base". Variables of "base" that carry a credential (HISTQ_GIT_TOKEN*, HISTQ_GIT_USER_*)
 *       are dropped.
 *       "credentials" count only for "network" and "background_fetch". Those that could say more in a config key or a
 *       helper's answer than they are, and a second one for a host, are left out. The URLs are not checked: send only
 *       what "git_env.network_token" attached, each with the host it gave.
 *       reply: {"env":{...},"secrets":[{"name":"HISTQ_GIT_TOKEN_0","credential":0,"form":FORM}]}
 *       The host sets each "name" to what "form" says of the credential at that place in the request. They are not in
 *       "env": with one left out git gets no token, and fails for a "bearer".
 *       Error: "ask_pass_missing", without fields, for "network" and "background_fetch" without an "ask_pass".
 *   {"git_env.terminal": {"profile": PROFILE, "base": {...}, "base_rules": SYSTEM, "language": "en_US.UTF-8",
 *                         "platform": PLATFORM}}
 *       For a shell, where git and ssh may prompt. "base" is the whole environment of the app; what belongs to Histq or
 *       to a git it runs is taken out. "language" is for LANG when it has none, or null to leave it so.
 *       reply: {"added":{...},"env":{...}}: what the profile adds, nothing without one, and everything together
 *
 *   {"git_env.valid_host": {"host": "GHE.example.com:8443"}}
 *       reply: {"host":"ghe.example.com:8443"}, or null for what is no host name with an optional port
 *   {"git_env.usable_token": {"token": "..."}}
 *       reply: {"valid":true}: printable ASCII without spaces and backslashes
 *   {"git_env.is_token_url": {"url": "https://ghe.example.com/o/r", "host": "ghe.example.com",
 *                             "allows_username": false}}
 *       "host" as "git_env.valid_host" gives it. "allows_username" lets https://me@... through, never a password: for
 *       Bitbucket and Azure DevOps.
 *       reply: {"valid":true} when git may send the host's token there
 *   {"git_env.is_lfs_stub": {}}     bytes: a pre-push hook
 *       reply: {"valid":true} for the one that "git lfs install" writes, never for over 4096 bytes.
 *       Look at the size of the file before reading it.
 *   {"guard.new": {"rules": RULES, "git": [2,54,0]}}
 *       reply: {"guard":7}, a handle for the "guard" of GIT, which many ops may use at once. It knows one watched
 *       worktree, so make one for each that has a watcher. "git" is the "version" of "git.find"; without it, or with
 *       null, it counts as an old one, which makes some commands slower. Make new ones when the user chooses another.
 *   {"guard.watch": {"guard": 7, "root": "/repo"}}
 *       reply: {}. A watcher now reports every change below "root", the top of a worktree; null when it stopped. Start
 *       the watcher first. What the guard knew is forgotten, also for the same "root".
 *   {"guard.changed": {"guard": 7, "paths": ["src/a.swift"]}}
 *       reply: {}. What the watcher reported, relative to "root"; null when anything may have changed: after an
 *       overflow, or for a name with half a character. Send it before the ops that read because of the change.
 *   {"read_env.cache": {}}
 *       reply: {"cache":7}, a handle for "read_env.drivers". It keeps the drivers of 32 folders. One is enough for all
 *       repositories, and many ops may use it at once.
 *
 * For hc_start. The git arguments are the core's own, and all these gits only read config: without a "timeout_ms" each
 * gets 10 s, and "allowed_exit_codes" does nothing. In the first three "env" is a read environment without drivers; for
 * the two about remotes that of a write will do as well.
 *
 *   {"git_env.read": {"git": GIT}}
 *       final: {"filter_drivers":["lfs"],"diff_drivers":[]}, for the ACCESS of a read in "cwd". A name can be empty,
 *       and can come more than once.
 *       Errors: "filter_driver_not_utf8", "diff_driver_not_utf8". Then nothing can turn that driver off: do not read.
 *   {"read_env.drivers": {"git": GIT, "cache": 7}}
 *       The same, but no git runs when nothing changed that the answer for this "cwd", "program" and "env" depends on.
 *       In doubt it did. GIT has no "args".
 *   {"git_env.credential_helpers": {"git": GIT}}
 *       final: {"credential_helpers":[["credential.helper","osxkeychain"],["hook.lint.enabled","false"]]}, for the
 *       ACCESS of a background fetch: the helpers of the user's own config, then an entry for each hook in any config,
 *       which turns it off. "core.hooksPath" does not stop those.
 *       Errors: "credential_helper_not_utf8"; "repo_sets_network_config" {keys}: the repository's own config has these
 *       http.* or remote.<name>.proxy keys, so do not fetch until the user asks.
 *   {"git_env.remotes": {"git": GIT}}
 *       final: {"remotes":["origin"]}
 *   {"git_env.remote_groups": {"git": GIT}}
 *       final: {"groups":["all"]}: the names of the remote groups (remotes.<name>) of every config. "git fetch <name>"
 *       takes the group when a remote has the name too.
 *   {"git_env.network_token": {"git": GIT, "target": TARGET, "credentials": [CREDENTIAL], "platform": PLATFORM}}
 *       Whether a command in "cwd" may carry tokens. "env" is the base, from "git_env.base": the op makes the read
 *       environment itself. For a clone, "cwd" is any folder that is there.
 *       final: one of
 *         {"attach":[{"credential":0,"host":"github.com"}]}    send these to "git_env.build", in this order: the
 *                               credential at that place in the request, with this "host" instead of its own. Only an
 *                               account of Azure DevOps can have another one, <organization>.visualstudio.com.
 *         {"no_token":{}}                        no credential is usable
 *         {"repo_network_config":{"keys":[]}}    the repository's own config has these keys (credential.*, http.*,
 *                               hook.*, remote.<name>.proxy, url.<base>.insteadof, url.<base>.pushinsteadof), or that
 *                               of the submodule
 *         {"remote_group":{"name":"all"}}        a fetch from this remote would fetch a group
 *         {"other_url":{}}                       a URL is on no credential's host, or there is none
 *         {"submodule_recursion":{"keys":[]}}    these keys make git go into submodules: never with a token
 *         {"lookup_failed":{}}                   any doubt, also when a git failed or took too long
 *       All but "attach" mean no token. A cancelled op ends with "cancelled".
 *   {"git_env.pre_push": {"git": GIT, "credentials": 1, "platform": PLATFORM, "folder": "/tmp/HistqHooks-1"}}
 *       The hook of a push with tokens: the only one in its "hooks_path", named "pre-push", and executable. It runs the
 *       repository's own hook without the tokens, or the commands of git-lfs with them. "env" is the environment of a
 *       write, which the repository's hook gets back, but for GIT_CONFIG_PARAMETERS: there it keeps what the push has,
 *       which is what the guard adds (SETTINGS below). Never put a credential in that variable or in a "-c" of the
 *       push. "credentials": how many "git_env.build" gets for the push.
 *       "folder": where the op makes a new folder with the script in it, both for the user alone, or null for a host
 *       that does so itself, as on Windows. The host removes the folder after the push.
 *       final: {"script":"#!/bin/sh\n..."}
 *       Error: "write_failed" {message}, also when "folder" is there already.
 *
 *   Each may also fail as its gits do, and with "listing_malformed" when git wrote something unexpected.
 *
 *   SYSTEM = "mac" | "windows" | "linux", whose variables are kept or taken out
 *   PROFILE = that of the app's own file, or null
 *   ACCESS = "write"                                   a user action
 *            | "clone"                                 one that got no token: a write with "clone_protocols"
 *            | {"read": {"filter_drivers": ["lfs"], "diff_drivers": []}}     an automatic read, with the drivers that
 *                                                      the config names there
 *            | {"network": "fetch"}                    a fetch or a clone with a token
 *            | {"network": {"push": {"hooks_path": "/tmp/hooks"}}}           a push with a token; no hooks but these
 *            | {"background_fetch": {"credential_helpers": [["credential.helper","osxkeychain"]]}}     a fetch nobody
 *                                                      clicked, with what "git_env.credential_helpers" gave
 *   TARGET = {"fetch": {"remotes": ["origin"]}}        every fetch URL of these remotes
 *            | {"push": {"remote": "origin"}}          every push URL of this one
 *            | {"clone": {"url": "https://..."}}       as the user typed it
 *            | {"submodule": {"path": "libs/a"}}       a fetch or a clone of the submodule with this path in
 *                                                      .gitmodules, but not of those in it
 *   CREDENTIAL = {"kind": "github" | "gitlab" | "bitbucketCloud" | "bitbucketDataCenter" | "azureDevOps",
 *                 "host": "github.com", "username": "me", "token": "..."}
 *   FORM = "token"
 *          | "username"    "x-access-token" for github, "x-token-auth" for bitbucketCloud, else its "username"
 *          | "bearer"      "Authorization: Bearer " and the token
 *   PLATFORM = {"hooks_off": "/dev/null",        where no hook can be; "NUL" on Windows
 *               "ssh_program": "ssh",            or a path
 *               "ask_pass": "/usr/bin/false",    a program that always fails, or null when the host has none
 *               "unc_rules": RULES,              with "windows" a key on a share or a device is never used
 *               "path_rules": RULES,             with "windows" a shell gets paths with "/" for "\"
 *               "ignore_env_case": false,        whether PATH and Path are one variable. The first spelling stays.
 *               "clone_protocols": null,         a GIT_ALLOW_PROTOCOL, or null
 *               "root_folder": "/",              an absolute folder that is in no repository
 *               "git_folder": null}              the folder of the git that runs
 *       RULES = "posix" | "macos" | "windows". Every key must be there, as must the others here that may be null.
 */

/*
 * THE LOG. An app either keeps the commits itself (COMMITS) or reads them from a version: an immutable log with its
 * graph, behind a handle. A later version shares the memory of the earlier one, and both can be read from any thread.
 *
 *   QUERY = {"order": "date" | "branch",
 *            "hidden": ["refs/heads/x"],     optional: full names of the branches and tags that are left out
 *            "solo": ["refs/heads/y"],       optional: with one, only these branches and HEAD are read
 *            "also_from": ["<hash>"]}        optional: commits that are read too, such as the bases of stashes
 *           What is no such name or hash is left out.
 *   LAYOUT = {"coloring": "branch" | "column",
 *             "pinned": ["<hash>"],          optional: the tips of the pinned branches, for the lanes from the left on
 *             "max_lanes": 4096,             optional: a wider graph is a "graph_too_wide"
 *             "top": [SYNTHETIC],            optional: the rows above all commits, such as this worktree's changes
 *             "hung": [SYNTHETIC]}           optional: the rows right above their base, such as stashes
 *   SYNTHETIC = {"kind": "wip" | "stash" | "worktree_wip", "base": "<hash>" | null}
 *           A row that is no commit. The replies name it by its place in the host's list.
 *   VERSION = {"handle":7,"count":500,"lanes":3,"complete":false}
 *           "count" commits; "lanes" is the most a row draws in. Only a first page is not "complete".
 *
 * For hc_start, GIT as above:
 *
 *   {"log.commits": {"git": GIT, "query": QUERY, "first_rows": 500}}
 *       For a host that keeps the commits.
 *       items: {"commits":500} and COMMITS: "first_rows" of them, 1 to 8192, while git still runs, then up to 8192
 *       each. The core keeps none of them. After a cancel no more come.
 *       final: {"total":1000000}
 *   {"log.new_commits": {"git": GIT, "query": QUERY, "tips": ["<hash>"]}}
 *       What a read lists now that the one with these tips ("log.tips", "log.tips_of") did not. "hidden" and "order"
 *       must be the same as then.
 *       items: as above, the children before their parents
 *       final: {"complete":true}; false when nothing proves that this is the whole difference: always with "solo",
 *       without tips or with a replace ref in the repository, and after a reset or a deleted branch. Then no item came:
 *       read everything again. The core cannot see that a shallow repository was deepened.
 *   {"log.read": {"git": GIT, "query": QUERY}}
 *       Asks the host "log_layout" at once, while git runs (hc_host_callback), and waits for the answer.
 *       items: {"version":VERSION}, the first page while git still runs, then the complete log; a short log, or one
 *       that is there before the layout, has only the complete one
 *       A row of "top" whose base the complete log does not have keeps its line down to the end: "log.lay_out" with the
 *       same layout takes the line away, as "log.reload" does by itself.
 *       final: {"total_us":1,"first_page_us":1,"index_us":1,"layout_us":1}; first_page_us is null without a first page
 *   {"log.reload": {"handle": 7, "git": GIT, "query": QUERY}}
 *       The version after a complete one, read as "log.new_commits" does. Asks "log_layout" once those are read.
 *       final: {"version":VERSION}, or {"version":null} for what cannot be proven, for a first page and for another
 *       "order": then "log.read"
 *   {"log.lay_out": {"handle": 7, "layout": LAYOUT}}
 *       final: {"version":VERSION}, the same commits with another graph
 *
 * For hc_start, on a version, whose rows are the places of its commits from 0 on. These look at every commit they are
 * asked about, and end within a few milliseconds after a cancel. An author is a name with an email, compared byte for
 * byte: who of them are one person is the host's to say.
 *
 *   {"log.authors": {"handle": 7, "candidates": CANDIDATES}}
 *       "candidates" is optional: all commits when left out.
 *       final: no JSON; AUTHORS, each one once, in the order of their first commit among the candidates
 *       11 ms for a million commits by one author, 0.2 s by 100,000.
 *   {"log.rows_by": {"handle": 7, "authors": [0, 40]}}
 *       "authors": where AUTHOR_NAMES are in the byte section
 *       final: {"count":12}, the commits by any of them
 *              u64 word[(commit count + 63) / 64]: bit i % 64 of word i / 64 is commit i's, as in "graph.head_reach"
 *   {"log.catch_up": {"handle": 7, "candidates": CANDIDATES, "tips": [HASH], "checked": [0, 2], "authors": [0, 40],
 *                     "cap": 400}}
 *       What happened in the candidates. "tips": those of all branches that may be shown, in any order and number; one
 *       that is not in the log reaches nothing. "checked": the places in "tips" of the branches to show, all when left
 *       out. "authors": those to show, as above, all when left out.
 *       A candidate is kept when one of those authors wrote it and a checked tip reaches it. While every tip that
 *       reaches a candidate is checked, those that no tip reaches are kept too.
 *       final: {"total":812,"picked":400}: how many are kept, and how many of them follow, the first "cap" of the log
 *              u64 reached[W] | u64 mask[picked][W] | i32 row[picked], with W = (tip count + 63) / 64
 *              Bit k % 64 of word k / 64 is tip k's. "reached": it reaches a candidate, checked or not. "mask": it is
 *              checked and reaches this commit.
 *       4 ms for a million candidates and up to 64 tips, and as much for every 64 more that are among them.
 *
 *   CANDIDATES = {"first": 500}, the commits above row 500, or {"rows": [0, 40]}, where i32 row[...] is in the byte
 *                section, in any order. What is no row and what comes twice does not count.
 *
 * For hc_call, on a version:
 *
 *   {"log.find": {"handle": 7, "hash": "<40 or 64 lowercase hex digits>"}}
 *       reply: {"row":12}, or {"row":null} when the version has no such commit
 *   {"log.find_all": {"handle": 7, "hash_len": 20}}    bytes: hash[...], "hash_len" raw bytes each, 20 or 32
 *       reply: no JSON; i32 row[...], one for each hash, -1 when the version has no such commit
 *       30 to 60 ms for a million.
 *   {"log.hashes_at": {"handle": 7, "range": {"first": 100, "count": 60}}}
 *       Without "range" the bytes are i32 row[...], in any order. Any number that is no row is an "invalid_message".
 *       reply: {"hash_len":20}, 0 for a log without commits
 *              hash[...], "hash_len" raw bytes each, one for each row. A range over the end is cut, as below.
 *       10 ms for a million.
 *   {"log.tips": {"handle": 7}}
 *       reply: {"tips":["<hash>"]}, the commits that are no parent of another one; none for a first page
 *   {"log.commits_at": {"handle": 7, "first": 100, "count": 60}}
 *       reply: no JSON; COMMITS. A range over the end is cut, down to no commits at all.
 *   {"log.synthetic": {"handle": 7}}
 *       reply: no JSON; ROWS without a row: every one is PLACED, in the order they are drawn. Those at the top come
 *       first. A hung row without its base in a complete log is one of them.
 *
 * For hc_call, for a host that keeps the commits:
 *
 *   {"log.arguments": {"query": QUERY}}
 *       reply: {"arguments":["log",...]}, git's arguments for a log
 *   {"log.tips_of": {}}         bytes: HISTORY                        reply: no JSON; i32 position[...] of the tips
 *   {"log.tips_adding": {}}     bytes: u32 count | ID[count], the tips before | COMMIT_IDS, the new commits
 *       reply: no JSON; i32 place[...] of the tips now, in the list of the new commits followed by the tips before
 *   {"log.merge_by_date": {}}
 *       bytes: u32 new count | u32 old count | i64 time[new count] | i64 time[old count], the committers' |
 *              u32 start[new count + 1] | i32 parent[...], as in HISTORY, but positions in the old log
 *       reply: no JSON; i32 above[new count]: how many old commits come before each new one. New ones with the same
 *       number keep their order.
 *
 * THE GRAPH, for a host that keeps the commits; all for hc_call. A graph lays out commits as they come, in calls of any
 * size: "graph.append_synthetic" for the rows at the top, "graph.hang", then "graph.append" in the log's order. A call
 * cannot be cancelled, so send pages of a few thousand.
 *
 *   {"graph.new": {"coloring": "branch" | "column", "pinned": ["<id>"], "max_lanes": 4096}}
 *       The last two are optional, as in LAYOUT. An id is a hash, or any other text in the tests.
 *       reply: {"handle":7}
 *   {"graph.clone": {"handle": 7}}                               reply: {"handle":8}, which goes on by itself
 *   {"graph.append": {"handle": 7}}    bytes: COMMIT_IDS         reply: no JSON; ROWS, the hung ones PLACED
 *   {"graph.append_synthetic": {"handle": 7, "rows": [SYNTHETIC]}}    reply: no JSON; ROWS, none PLACED
 *   {"graph.hang": {"handle": 7, "rows": [SYNTHETIC]}}           reply: empty
 *   {"graph.waiting": {"handle": 7}}
 *       reply: no JSON; u32 number[...], the hung rows whose base has not come, counted over all "graph.hang"
 *
 * What a log reaches; for hc_call, on a version or on what the host sends. With "handle" the log is that version, and
 * "tips" are hashes: [HASH | null]. Without both, the bytes are HISTORY | i32 tip[...] up to the end. The replies are
 * the same.
 *
 *   {"graph.claims": {"head": "main" | null, "locals": ["main"], "remotes": ["origin/main"], "rules": RULES}}
 *       The branch each commit is on. The tips are those of the locals, then of the remotes. RULES as in TEXT CALLS.
 *       reply: {"names":["main","origin/main"]}, the branches in the order they claim commits
 *              i32 claim[commit count], a place in "names", or -1
 *   {"graph.worktree_masks": {}}
 *       reply: no JSON; u64 mask[commit count]: bit k is set when tip k reaches the commit. Tips from the 65th on are
 *       left out.
 *   {"graph.head_reach": {}}
 *       One tip, HEAD. reply: no JSON; u64 word[(commit count + 63) / 64]: bit i % 64 of word i / 64 is commit i's
 *   {"graph.lane_line": {"at": 12, "handle": 7}}
 *       The line through commit "at". Without "handle" the bytes are the commits of its lane, in the log's order:
 *       { i32 position | i32 where the host's index has its hash: the same, unless the log lists it twice |
 *         i32 position of its first parent, or -1 }[...]
 *       reply: no JSON; i32 position[...] in the log's order; none when "at" is no commit of the lane or the log
 *   {"graph.first_parents": {"handle": 7, "head": HASH}}
 *       reply: {"line":9}, HEAD and its first parents in this version, which the line keeps alive. It is walked only as
 *       deep as it was asked for, and only once: 5 ms for a million commits, a few microseconds when asked again. It
 *       does not find the parents of all commits (below); while they are not known, those 5 ms are up to 75.
 *   {"graph.places": {"line": 9, "to_merge": false}}    bytes: i32 row[...]
 *       reply: no JSON; i32 place[...], one for each row: how many first parents below HEAD (0), -2 on the line but at
 *       its first merge or below, -1 not on the line. With "to_merge" the walk ends at that merge, and a row below it
 *       can be -1 too.
 *
 * PACKED. Numbers are little-endian and not aligned. A position is that of a commit in the log, -1 for one outside of
 * it; any other number that is no position is an "invalid_message". RANGE = u32 start, in bytes from the start of the
 * byte section | u32 count.
 *
 *   COMMITS = u32 commit count | u32 name count | u32 hash length, 40 or 64, 0 without a commit | u32 0
 *             commit[commit count], 64 bytes each:
 *                0 i64 author time, Unix seconds      8 i64 committer time
 *               16 RANGE hash, hex digits            24 RANGE parents, count hashes, the first parent first
 *               32 RANGE subject, count bytes        40 RANGE body, without its final line breaks
 *               48 u32 author name  52 u32 author email  56 u32 committer name  60 u32 committer email: places in name
 *             RANGE name[name count], for many commits one string; a name can come twice
 *             the texts, UTF-8 from the repository: show them, never trust them
 *   ROWS    = u32 row count | u32 placed count | u32 segment count | u32 0
 *             ROW[row count] | PLACED[placed count] | hc_log_segment[segment count]
 *   ROW     = 32 bytes: u32 lane | u32 width | u32 color | u32 0 | RANGE top | RANGE bottom, as in hc_log_row
 *             Halves with the same range are equal: on a straight stretch a host can share one array.
 *   PLACED  = 48 bytes: u32 list: 0 top, 1 hung | u32 number, the place in that list | u32 above, the commit below it |
 *             u32 1 for a row at the top, which stands above all that are not | ROW
 *             A row that is no commit.
 *   AUTHORS = u32 author count | { RANGE name | RANGE email | u32 commits }[author count] | the texts, as in COMMITS
 *   AUTHOR_NAMES = { u32 length in bytes | the name, UTF-8 | u32 length in bytes | the email, UTF-8 }[...] up to the
 *             end of their bytes; either can be empty
 *   ID      = u32 length in bytes | the id
 *   COMMIT_IDS = { u32 parent count | ID | ID[parent count] }[...] up to the end of the bytes
 *   HISTORY = u32 commit count | u32 start[commit count + 1] | i32 parent[...]
 *             The parents of commit i are parent[start[i]] up to parent[start[i + 1]], the first parent first. start[0]
 *             is 0, the last start is the number of parents.
 *
 * After a "log.reload" with new commits the first question about the whole log finds the parents of all commits, which
 * takes 30 to 100 ms for a million: "log.catch_up", or in THE GRAPH the claims, masks, HEAD's reach and the lane line.
 * The others then have them. A complete "log.read" has them from the start, and "log.lay_out" and a "log.reload" without
 * new commits take them along. The times given here are those with the parents known.
 *
 * The errors: "no_handle", also for a handle of another kind; "graph_too_wide" {lanes}, what the row needs;
 * "graph_failed" for every later call on a graph with that error, which only hc_release is good for; "too_large" for a
 * reply over 4 GB.
 */

/*
 * THE READERS: what else git tells about a repository. RANGE, COMMITS and PACKED as in THE LOG, GIT as above.
 *
 * TEXTS. Every text here is git's own bytes from the repository, which are not always UTF-8: the core changes nothing.
 * Decode each one by itself and put U+FFFD in place of what is invalid, as String(decoding:as:) and Encoding.UTF8 do.
 * Only the texts of COMMITS have that done already. Show texts, never trust them. A RANGE that starts at 0 says that
 * there is no text, which is not the same as an empty one. Ranges can overlap: a short name lies in its full name.
 *
 * For hc_start. The git arguments are the core's own. The replies have no JSON, only what is named here:
 *
 *   {"status.read": {"git": GIT}}                            final: STATUS, without the changes inside submodules
 *   {"refs.read": {"git": GIT}}                              final: REFS
 *       Runs three gits at once. When several fail, the error is always that of the same one. The two that ask for HEAD
 *       may also end with 1, whatever "allowed_exit_codes" says: that is a detached HEAD, or a branch without a commit.
 *   {"reflog.read": {"git": GIT}}                            final: REFLOG, that of HEAD, the newest first
 *   {"stashes.read": {"git": GIT}}                           final: STASHES, the newest first
 *   {"worktrees.read": {"git": GIT, "refuse": REFUSE}}       final: WORKTREES
 *   {"commit_stats.read": {"git": GIT, "hashes": ["<hash>"]}}    final: COMMIT_STATS
 *       What is no hash is left out, as is a commit that the repository does not have. No git runs when none is left.
 *   {"file_history.pages": {"git": GIT, "path": "src/a.c", "revision": "main", "follow": false, "page": 200,
 *                           "first_ms": 100}}
 *       The commits that changed "path", from the root of the worktree and never a pattern, the newest first.
 *       "revision" is optional, HEAD when left out or null; "follow", false when left out, goes on with the old path
 *       below a rename.
 *       items: {"commits":200,"files":[24000,8000]} and COMMITS, without bodies; HISTORY_FILES are at "files", with
 *       ranges that count from the start of the byte section too
 *       They come while git still runs: the first one with "page" commits or once "first_ms" have passed, each later
 *       one when "first_ms" have passed since the one before, and what is left at the end. None is empty, and none has
 *       more than 8192 commits. A commit goes out when git writes the next one. After a cancel no more come.
 *       final: {}
 *   {"blame.lines": {"git": GIT, "path": "src/a.c", "revision": "main"}}
 *       Where the lines come from, as git finds it, without their text. Without "revision", or with null, the file as it
 *       is in the worktree.
 *       items: {"runs":12} and BLAME_RUNS, at most every 100 ms, none of them empty. After a cancel no more come.
 *       final: {}
 *   {"blame.read": {"git": GIT, "path": "src/a.c", "revision": "main"}}    final: BLAME, with the text of the lines
 *       With "revision" these two run a git before that names its commit. One that is no commit is a "git_failed",
 *       which does not say the revision.
 *
 * For hc_call, for output of a git that did not run here, in the bytes. The replies are the same:
 *
 *   {"worktrees.parse": {"refuse": REFUSE}}    git worktree list --porcelain -z
 *   {"commit_stats.parse": {}}                 git log --numstat -z --format=%x1e%H%x1f%P
 *   {"blame.parse": {}}                        git blame --porcelain, also when it was cut
 *
 *   REFUSE = "none" | "posix" | "windows"
 *            The worktrees that are only counted: by these rules, those whose path is not absolute, or on Windows is a
 *            network or device path. An entry of a repository can name any path, and to look at a share already tells
 *            its server who the user is.
 *
 * PACKED. Times are Unix seconds. "0 without" says that the number is 0 when there is none.
 *
 *   STATUS  = 48 bytes: 0 i64 ahead    8 i64 behind, 0 without
 *                      16 RANGE commit, none on a branch without one    24 RANGE branch, none for a detached HEAD
 *                      32 RANGE upstream, such as origin/main
 *                      40 u32 flags: 1 "ahead" is known, 2 "behind" is known    44 u32 entry count
 *             { 32 bytes: 0 i64 similarity of a rename or copy in percent, 0 without
 *                         8 RANGE path    16 RANGE path before a rename or copy
 *                        24 u8 kind: 0 ordinary, 1 renamed, 2 copied, 3 unmerged, 4 untracked, 5 ignored
 *                        25 u8 index    26 u8 worktree: git's letter for the change, one of MTADRCU, or "."    27 u8 0
 *                        28 u32 flags: 1 submodule, 2 "similarity" is known }[entry count]
 *             the texts. The entries are in git's order.
 *   REFS    = 32 bytes: 0 u32 local count    4 u32 remote count    8 u32 tag count
 *                      12 u32 HEAD: 0 on a branch, 1 detached, 2 on a branch without a commit
 *                      16 RANGE short name of HEAD's branch, none when detached    24 RANGE HEAD's commit, none for 2
 *             { 64 bytes: 0 i64 ahead    8 i64 behind    16 i64 committer time of its commit, 0 without
 *                        24 RANGE full name    32 RANGE short name    40 RANGE commit    48 RANGE upstream, short
 *                        56 u32 flags: 1 the time is known, 2 the upstream is gone, 4 HEAD is on it
 *                        60 u32 0 }[local count]
 *             { 48 bytes: 0 i64 committer time, 0 without    8 RANGE full name    16 RANGE short name
 *                        24 RANGE remote, the short name up to its first "/"    32 RANGE commit
 *                        40 u32 flags: 1 the time is known    44 u32 0 }[remote count]
 *             { 36 bytes: 0 RANGE full name    8 RANGE short name    16 RANGE target, the tag object of an annotated tag
 *                        24 RANGE commit, none for the tag of a tree or a blob    32 u32 1 when annotated }[tag count]
 *             the texts. Each list is in the order of the full names, and a remote's HEAD is left out.
 *   REFLOG  = u32 count | u32 0
 *             { 40 bytes: 0 i64 time    8 i64 n of HEAD@{n}    16 RANGE hash, where HEAD went
 *                        24 RANGE action, such as "commit (amend)", empty without one    32 RANGE message }[count]
 *             the texts
 *   STASHES = u32 count | u32 0
 *             { 40 bytes: 0 i64 time    8 RANGE hash    16 RANGE base, the commit it was made on    24 RANGE message
 *                        32 RANGE other parents, count RANGEs of a hash each: the index, the untracked files }[count]
 *             The place in the list is n of stash@{n}. Behind it the RANGEs of the other parents, then the texts.
 *   WORKTREES = u32 count | u32 refused count
 *             { 44 bytes: 0 RANGE path, as git writes it: C:/Users/... on Windows
 *                         8 RANGE commit, none in a bare repository and on a branch without one
 *                        16 RANGE full name of the branch, none for a detached HEAD
 *                        24 RANGE why it is locked, empty without a reason, none when it is not locked
 *                        32 RANGE why git could prune it, none when it could not
 *                        40 u32 flags: 1 detached, 2 bare, 4 the main one }[count]
 *             the texts. Git lists the main one first; when that is refused, no other one takes its place.
 *   COMMIT_STATS = u32 commit count | u32 file count
 *             { 20 bytes: 0 RANGE hash    8 RANGE files, count of the records below
 *                        16 u32 1 for a merge, which has no files }[commit count]
 *             { 40 bytes: 0 i64 lines added    8 i64 lines deleted, 0 without
 *                        16 RANGE path    24 RANGE path before a rename
 *                        32 u32 flags: 1 "added" is not known, 2 "deleted" is not known, both for a binary file
 *                        36 u32 0 }[file count]
 *             the texts. Of two commits with one hash the last one counts.
 *   HISTORY_FILES = { 20 bytes: 0 RANGE path    8 RANGE path before a rename or copy
 *                              16 u32 git's letter, one of AMDRCT, 0 when git lists no file, as for a merge }[...]
 *             the texts. One for each of the COMMITS before them, in their order.
 *   BLAME_COMMIT = 32 bytes: 0 i64 author time    8 RANGE hash, all zeros for lines that are in no commit yet
 *                           16 RANGE author name    24 RANGE summary
 *   BLAME_RUNS = u32 commit count | u32 run count | BLAME_COMMIT[commit count]
 *             { 16 bytes: 0 u32 line in the file    4 u32 line in the commit    8 u32 line count
 *                        12 u32 commit: its place among those of all items so far, from 0 on }[run count]
 *             the texts. A run is neighbouring lines from one commit, and lines count from 1. The runs are in no order,
 *             and a commit comes only in the item with its first run. The lines may be more than the host's own file
 *             has: it can change meanwhile.
 *   BLAME   = u32 commit count | u32 line count | BLAME_COMMIT[commit count]
 *             { 20 bytes: 0 u32 line in the file    4 u32 line in the commit    8 u32 commit, its place here
 *                        12 RANGE text without its line feed }[line count]
 *             the texts. No line number of a blame, up to the end of a run, is over 2^31 - 1.
 *
 * SUBMODULES, for hc_start. Unlike the others these reply with JSON, where U+FFFD stands for what is not UTF-8. The
 * "env" of the GIT is the base, from "git_env.base": the ops make the read environment of each checkout themselves.
 * "platform" is a PLATFORM of THE GIT ENVIRONMENT, and by its "path_rules" no path from the repository leads out of the
 * worktree or into a .git. "links" says what happens to links between the worktree and a checkout: "inside" follows
 * them when the checkout is still in the worktree, "refuse" reads no checkout below one, also a junction, nor one that
 * is a link or whose .git is one. A checkout without a .git of its own is none, nor is one whose repository has another
 * work tree or none (core.worktree, core.bare). By the "path_rules" "windows" the folders that its .git, "commondir"
 * and core.worktree name must be on a drive of this computer, or on the drive or share of the checkout itself: a
 * checkout that leads elsewhere is none, and that place is not touched. There a checkout whose .git is a link is none,
 * also with "inside".
 *
 *   {"submodules.list": {"git": GIT, "platform": PLATFORM, "links": "inside" | "refuse"}}
 *       Those that both .gitmodules and the index of the worktree "cwd" have, each before those in it, in the order of
 *       the index. Without a .gitmodules no git runs. One whose commit is in conflict is left out.
 *       final: {"submodules":[{"name":"a","path":"libs/a","url":"https://...","branch":null,"recorded":"<hash>",
 *               "state":"checked_out","head":"<hash>","head_branch":"main","changes":0}]}
 *       "path" is from the root of "cwd" also for a nested one, "url" and "branch" are those of .gitmodules or null,
 *       and "recorded" is what the index has. "state" is "checked_out", "not_checked_out", or "not_initialized" when
 *       the config has no URL for it. "head", "head_branch" (null also when detached) and "changes", the entries of its
 *       status, are those of the checkout. One that git cannot read is not checked out, nor is one whose status is over
 *       512 MB. A "timeout" ends the op, as do the errors of "git_env.read" about a driver. At most 10000 come, and
 *       nothing below 16 levels.
 *   {"submodules.recorded": {"git": GIT, "platform": PLATFORM, "revision": "HEAD~1"}}
 *       final: {"recorded":{"libs/a":"<hash>"}}, the commit that "revision" has for each path of .gitmodules
 *   {"submodules.change": {"git": GIT, "platform": PLATFORM, "links": ..., "from": "<hash>", "to": "<hash>",
 *                          "limit": 50}}
 *       The commits between two pointers of the checkout "cwd". "from" is null for a new submodule.
 *       final: {"change":{"ahead":1,"behind":0,"commits":[SUBMODULE_COMMIT]}}, at most "limit" of them, the newest
 *       first; or {"change":null} when one is no full hash, or "cwd" is no checkout or lacks one of them
 *   {"submodules.commits": {"git": GIT, "platform": PLATFORM, "links": ..., "hashes": ["<hash>"]}}
 *       final: {"commits":[SUBMODULE_COMMIT]}, in the order of "hashes" and without refs. A commit that the checkout
 *       lacks is left out. Empty when one is no full hash, or "cwd" is no checkout.
 *
 *   SUBMODULE_COMMIT = {"hash":"<hash>","subject":"...","author":"Ada","time":1700000000,
 *                       "refs":["HEAD -> main","tag: v1"],"is_new":true}
 *           "is_new" is false for a commit that the pointer went back past.
 *
 *   For hc_call: {"submodules.is_checkout": {"folder": "/repo/libs/a", "parent": "/repo", "links": ...,
 *                                            "path_rules": RULES}}    reply: {"is_checkout":true}
 *       Whether the ops would let git read "folder" as the checkout of a submodule of "parent". It looks at the disk
 *       and runs no git, so it does not tell a .git that is no repository, nor one with another work tree.
 */

/*
 * DIFFS AND PATCHES. RANGE as in THE LOG, GIT as above, TEXTS as in THE READERS: git's own bytes, from a repository or
 * a file that nobody trusts. The git arguments are the core's own, and so are the exit codes that git may end with,
 * whatever "allowed_exit_codes" says. "cwd" is the root of the worktree, and every path is from there and never a
 * pattern. In all replies here that have no JSON, the bytes are only what is named.
 *
 * For hc_start:
 *
 *   {"diff.read": {"git": GIT, "source": SOURCE, "paths": ["src/a.c"], "context": 3, "ignores_whitespace": false}}
 *       final: DIFF
 *       Optional: "paths", all when left out or empty, and a rename needs both of its paths; "context", git's 3 lines
 *       when left out or null, and never less than 1; "ignores_whitespace", false when left out: git gets -w, and
 *       "patch.build" refuses these files.
 *   {"diff.patch_text": {"git": GIT, "source": TEXT_SOURCE}}
 *       final: the bytes of the whole diff as git prints it
 *   {"diff.compare_files": {"git": GIT, "base": "main", "head": "topic"}}
 *       final: the bytes of git diff --name-status -z. "head" as in "compare".
 *   {"diff.file": {"git": GIT, "revision": "HEAD", "path": "src/a.c"}}
 *       final: the bytes of the file, without any filter. "revision" is a commit, "" for the index, or ":2" or ":3" for
 *       a side of a conflict.
 *   All four: "missing_objects" {stderr_tail} says that the repository is a partial clone and lacks an object, which no
 *   read ever fetches. "stderr_tail" as in "git_failed".
 *
 *   SOURCE = "unstaged"      the index and the worktree, without untracked files
 *            | "staged"      HEAD, or nothing on a branch without a commit, and the index
 *            | {"commit": "<revision>"}    its first parent, or nothing without one, and the commit, also for a merge
 *            | {"compare": {"base": "main", "head": "topic"}}    two commits; with "head" null "base" and the worktree,
 *                      without untracked files and changes in submodules
 *   TEXT_SOURCE = "unstaged" | "staged" | {"commit": "<revision>"}
 *            | "staged_against_parent"    the first parent of HEAD, or nothing without one, and the index
 *            | {"branch": {"base": "main", "head": "topic"}}    what "head" changed since it left "base"
 *
 *   {"patch.apply": {"git": GIT, "action": ACTION, "paths": ["src/a.c"], "links": "inside" | "refuse",
 *                    "path_rules": RULES}}    bytes: the patch of "patch.build"
 *       final: {}
 *       It writes: hold the turn in THE WRITE LANE, and give git the environment of a write. "timeout_ms" of the GIT is
 *       the only limit. With "links" "refuse" the core looks at each of "paths", the old and the new path of the file,
 *       right before git starts, as "paths.below_link" does without "leaf": "path_inside_link" {path} is the first one
 *       through which git could leave the worktree. "inside" leaves links to git.
 *   {"patch_file.commits": {"git": GIT, "hashes": ["<hash>"]}}
 *       final: the bytes of a mail for each commit, for git am. "hashes" are in the order of the log, the newest first,
 *       and the mails the other way round. A merge gets none. "invalid_object_id" {index}: which one is no hash.
 *   {"patch_file.working_tree": {"git": GIT, "part": "unstaged" | "staged" | "all", "untracked": ["new.c"]}}
 *       final: the bytes of a patch. "all" is against HEAD, or nothing on a branch without a commit. The files in
 *       "untracked" are added as new ones, but not for "staged".
 *   {"patch_file.file": {"git": GIT, "path": "src/a.c", "original_path": null, "source": FILE_SOURCE}}
 *       final: the bytes of a patch, or of a mail for a commit. "original_path" is the old path of a rename.
 *       FILE_SOURCE = "unstaged" | "staged" | "untracked" | {"commit": "<hash>"}
 *   These three: "nothing_to_export" instead of an empty patch.
 *   {"patch_file.paths": {"git": GIT}}    bytes: a patch with its last line feed
 *       final: the bytes of all its paths, each with a zero byte behind it: the new path of each file, then the old
 *       ones, the last file first. The same path can come more than once, and one can be empty. This git reads no
 *       repository, also not the one at "cwd", and looks at none of the paths. Nothing is checked, neither the patch
 *       nor where a path leads, so check the paths before git applies the patch.
 *   {"patch_file.preview": {"git": GIT, "links": "inside" | "refuse", "path_rules": RULES}}
 *       bytes: a patch with its last line feed
 *       What it would do to the worktree. It checks the patch as "patch_file.validate" does, with the same errors, but
 *       adds no line feed. The worktree, the index and the refs stay as they are, but a three-way check can leave
 *       objects that nothing uses in the object folder. "links" as in "patch.apply", for each path of the patch, but a
 *       path that is refused makes the verdict "fails". Always "refuse" on Windows: there git would look at a path on a
 *       server before it says no, which sends the user's credentials there. The paths come from a git that looks at
 *       none of them, as in "patch_file.paths". No merge driver of the config runs: a file that has one counts as a
 *       conflict. "listing_malformed" when git wrote something unexpected about them.
 *       final: {"files":[{"path":"src/a.c","additions":1,"deletions":0,"is_binary":false}],"verdict":VERDICT,
 *               "is_mailbox":false,"mail_count":0}
 *       Each path comes once, with the sum over all mails, in the order of the patch; for a rename it is the new one.
 *       "is_mailbox" and "mail_count" as in "patch_file.mails".
 *       VERDICT = "clean" | "three_way" | {"fails":"error: ..."}
 *                 "three_way": only with git apply --3way, which may still leave conflicts. "fails" is git's own text,
 *                 or "error: invalid path '...'" for one that "links" refuses. It also fails when the name of a merge
 *                 driver is not UTF-8: then nothing can turn it off, and nothing merges.
 *
 * For hc_call:
 *
 *   {"diff.parse": {"ignores_whitespace": false}}    bytes: the output of git diff
 *       reply: DIFF. "ignores_whitespace", false when left out: git got -w.
 *   {"diff.parse_hunks": {}}    bytes: a patch without the header of a file, as code hosts give it    reply: HUNKS
 *   {"patch.build": {"action": ACTION, "selected": [900, 16]}}
 *       bytes: a DIFF with exactly one file, then at "selected" { u32 hunk | u32 line }[...], the places of the lines
 *       in the file and the hunk. Context is ignored. The texts can lie anywhere behind the records and share bytes,
 *       but each LINE belongs to one hunk.
 *       reply: the patch of these lines. With all lines that are added or removed it is that of the whole file, which
 *       also adds, deletes or renames it or changes its mode, but never with "revert".
 *       Errors, without fields and in this order: "whitespace_filtered", "combined_diff", "binary_file",
 *       "hunk_out_of_range" for numbers that do not fit an i32, "empty_selection".
 *   {"patch_file.validate": {}}    bytes: what may be a patch
 *       reply: {"needs_newline":false}. When true, add a line feed at the end: without it git takes the patch for a
 *       broken one. Errors: "patch_too_large" {limit} over 20 MB (20 << 20 bytes), "not_text" with a zero byte,
 *       "no_diff".
 *   {"patch_file.mails": {}}    bytes: any
 *       reply: {"is_mailbox":true,"mail_count":2}. "is_mailbox": it starts as a mail of git format-patch, so git am can
 *       apply it as commits. "mail_count": how many of them it has.
 *   {"diff.unquote": {"prefix": "a/"}}    bytes: a path as it stands in the header of a diff, maybe quoted
 *       reply: {"name":[0,7]} and the path. With "prefix" it is one behind --- or +++: that prefix and a tab at the
 *       end go, and {"name":null} is /dev/null. Without "prefix" it is one behind "rename from " and the like. What is
 *       not quoted from the start to the end comes back as it is.
 *   {"diff.unquote_start": {}}    bytes: a text that starts with a quoted path
 *       reply: {"name":[0,7],"end":9}, the path and where the text goes on; both null when no quotes close
 *   {"diff.header_names": {}}    bytes: what stands behind "diff --git "
 *       reply: {"names":[[0,7],[7,7]]}, the old and the new path without a/ and b/; or {"names":null} when that is not
 *       certain, as for two different paths without quotes
 *
 *   ACTION = "stage"      lines of an unstaged diff go into the index
 *          | "unstage"    lines of a staged diff go out of the index
 *          | "discard"    lines of an unstaged diff go out of the worktree
 *          | "revert"     lines of a commit go out of the worktree
 *
 *   DIFF    = u32 file count | u32 0 | FILE[file count] | HUNK of all files | LINE of all hunks | the texts
 *   HUNKS   = u32 hunk count | u32 0 | HUNK[hunk count] | LINE of all hunks | the texts
 *   FILE    = 60 bytes: 0 RANGE path before, none for an added file    8 RANGE path after, none for a deleted one
 *                      16 RANGE mode before, such as 100644    24 RANGE mode after, both none when git shows none
 *                      32 RANGE header: the lines from "diff " to "+++ ", each with its line feed
 *                      40 RANGE hunks, count HUNKs    48 i32 similarity of a rename or copy in percent, 0 without
 *                      52 u32 change: 0 added, 1 deleted, 2 modified, 3 renamed, 4 copied
 *                      56 u32 flags: 1 "similarity" is known, 2 binary, 4 combined, 8 read with -w
 *             A binary file has no hunks. A combined one is a merge against all its parents.
 *   HUNK    = 36 bytes: 0 i32 old start    4 i32 old count    8 i32 new start    12 i32 new count
 *                      16 RANGE section, what stands behind the second @@    24 RANGE lines, count LINEs
 *                      32 u32 columns
 *             In a combined diff the old range is that of the first parent, and "columns" says how many parents there
 *             are. Then that many bytes stand right before each content, a " ", "+" or "-" for each parent; else it is
 *             0.
 *   LINE    = 20 bytes: 0 RANGE content without its prefix and its line feed, but with a carriage return
 *                       8 i32 old line    12 i32 new line, 0 without
 *                      16 u8 kind: 0 context, 1 added, 2 removed
 *                      17 u8 flags: 1 it has an old line, 2 it has a new line, 4 the file ends here without a line feed
 *                      18 u16 0
 *             Start and count of a range together fit an i32. A header with larger numbers is none, so the file ends
 *             before it.
 */

/*
 * MERGES. Side A is ours (stage 2 of the index) and side B theirs (stage 3); the base is stage 1. GIT as above. RANGE
 * is here a byte field of the JSON.
 *
 * For hc_start:
 *
 *   {"merge.source": {"git": GIT, "path": "src/a.c", "size_limit": 1000000}}
 *       The versions of a file in conflict. "path" is from "cwd", the root of the worktree, and no pattern.
 *       "size_limit" in bytes, no limit when left out or null.
 *       final: CONTENT, and the bytes of the versions
 *       CONTENT = {"text": STAGES}             both sides have the file
 *               | {"binary": STAGES}           both have it, and a version has a zero byte
 *               | {"modify_delete": STAGES}    a side is missing
 *               | {"too_large": {"size":123,"stages":[1,2,3]}}    the largest version, larger than the limit, and which
 *                                                                 stages there are. None was read.
 *       STAGES  = {"base":RANGE,"a":RANGE,"b":RANGE}, null for each that does not exist. An empty file is a RANGE
 *                 with length 0.
 *       Errors: "not_conflicted"; "unreadable_size" {object} when git gives no number for one; "missing_objects" as in
 *       DIFFS AND PATCHES.
 *
 * For hc_call:
 *
 *   {"merge.regions": {"base": 120, "a": 90}}
 *       bytes: the base, side A and side B, one behind the other. "base" and "a" are the lengths of the first two, and
 *       the rest is side B. Without a base its length is 0.
 *       reply: REGION[...]
 *       They follow each other without a gap in all three versions. The lines that both sides kept are unchanged, and
 *       all between two runs of them is one region. A line ends behind each \n, which the last one may lack; a \r alone
 *       ends none. Lines are the same when their bytes are. "too_large" over 2 GB.
 *       On an M-series Mac 7 ms for 40,000 lines with 2,000 scattered changes on each side. The time grows with the
 *       number of lines times that of the changed lines that the base has too: at worst, with 40,000 lines in another
 *       order on each side, 12 s. It cannot be cancelled, so keep it away from the main thread.
 *
 *   REGION  = 28 bytes: 0 u32 kind: 0 unchanged, 1 changed in A, 2 changed in B, 3 the same change in both, 4 conflict
 *                       4 u32 start and u32 end in the base    12 the same in A    20 the same in B: places of lines
 *                       from 0, the end not included
 */

/*
 * THE GUARD keeps git away from the servers that a repository names. On Windows even a look at \\server\share sends the
 * user's credentials there, and git opens every place that the files of a downloaded repository name. So on Windows
 * give each GIT a "guard" ("guard.new" with the rules of Windows; by any other rules it checks nothing). Right before
 * the process starts, the core then checks the repository of "cwd" as git finds it, also from a folder in it, for a
 * linked worktree, a submodule and a bare one:
 *   - the places that the .git file, "commondir", "worktrees/<name>/gitdir" and the alternates name, each alternate
 *     with its own,
 *   - the config, "config.worktree" and every include, whatever its condition says. No value may be the path of a
 *     server or a device but the URL or the name of a remote or a submodule, those of url.*, and safe.directory. Where
 *     a key holds a path, that place is looked at too,
 *   - the names in the index, also in the shared one of a split index and in the untracked cache, and those in
 *     "MERGE_RR". Git looks at them as they are written there. One that leaves the worktree by the rules of Windows is
 *     refused (a server, a drive, "..", also ".. " and "..:x", or ".git" in any spelling); others that Windows cannot
 *     have, as git in WSL writes them, are fine. The index that GIT_INDEX_FILE in "env" names counts in place of the
 *     repository's. An index is read again only when it looks different from when it passed,
 *   - ".gitmodules", when it is a link,
 *   - the links in the git folder and in its "objects", "refs", "reftable", "info", "logs", "objects/info" and
 *     "objects/pack". DEEPER LINKS ARE NOT LOOKED FOR, such as one in "refs/heads". A "HEAD" that is itself a link is
 *     refused wherever it leads.
 * A place is fine on a drive of this computer, on the drive or share of "cwd" or of the user's home ("HOME", else
 * "USERPROFILE" of "env"), on any other drive with a letter, and on the share behind such a letter, because git writes
 * that instead of the letter; on the last three only without a link on the way.
 *
 * Else no git starts, there is no "process_started" and no FINISHED, and the op fails with
 *   {"kind":"refused_place","fields":{"file":"C:\\repo\\.git\\config","place":"\\\\server\\share\\x"}}
 *       "file" is the file or the link that names the place, "place" its text there, or null when it cannot be told or
 *       when the file cannot be read for certain, as a config with a mistake. Both come from the repository, for one
 *       line of a message: without the user part of a URL and control characters, and cut when they are very long.
 *       "file" is the name of a variable when "env" leads git to another repository (GIT_DIR, GIT_WORK_TREE,
 *       GIT_COMMON_DIR, GIT_OBJECT_DIRECTORY, GIT_ALTERNATE_OBJECT_DIRECTORIES). A GIT_WORK_TREE of "." passes when
 *       "cwd" itself is a git folder.
 *       It is "arguments" for a remote in "args", and then "place" is null.
 * Not checked: a path in the middle of a command, "-C" and "--git-dir" in "args", and the user's own config.
 *
 * NESTED REPOSITORIES. Most commands also open those in the worktree: submodules, and any other folder with a .git. So
 * they get the same check, with what is near for the opened one, and the git folders in its "modules" too, of
 * submodules without a checkout. One that names a server refuses the command. Without this check run only commands that
 * open none: log, show, blame, grep in a commit, cat-file, ls-tree, ls-files -s and -u, diff of two commits or with
 * --cached, diff-tree, format-patch, for-each-ref, rev-parse, rev-list, merge-base, stash list, worktree list, config,
 * remote and a few more, each only with the options that the core knows. Those that show a diff also need
 * --submodule=short, or diff.submodule=short in "env" as in a read environment: else the repository's config decides.
 * A git before 2.54 also opens the git folder of a submodule that somebody made by hand inside that of another one, as
 * "modules/sub/hooks". So with an older git, or without "git" in "guard.new", "branches", "hooks", "info", "lfs",
 * "logs", "objects", "refs", "rr-cache" and "worktrees" of each such git folder are searched too, which takes long with
 * much LFS. Not for status, add -A, clean, stash push and a fetch with fetch.recurseSubmodules=false in "env" or
 * --no-recurse-submodules, which open none: again only with the options that the core knows.
 * A worktree that only the config of a submodule names (core.worktree), as one in a .git, is searched every time.
 * To find them the core goes through all folders of the worktree, 4 at a time, also the ignored ones. After
 * "guard.watch" it does so once, and then looks only at what "guard.changed" reports: each path, all below it and the
 * .git of the folders above it. The nested repositories it knows are checked each time. For any other worktree, also
 * that of a submodule, it goes through all folders each time. A refused command keeps its changes for the next one. Of
 * several commands at once in a worktree one checks, and the others wait for it. With a watcher its result counts for
 * them too; without one only that of a check that began after they came. The letter of a drive and the share behind it
 * are two worktrees here: watch the one that is in "cwd".
 *   - The watcher reports a change a bit later than it happens. Until then another program's new .git goes unseen. Git
 *     itself writes none from a commit, so a checkout, a pull or a stash opens no such gap.
 *   - No link of the worktree is followed, also no junction, which git takes for a plain folder: git makes none, so the
 *     user or their tools did, and what it leads to is their own.
 *
 * REMOTES. Where a URL leads is not worked out, and only a path on a drive is looked at (see below). Two kinds:
 *   - ASKED FOR: the remote that "args" of fetch, pull, push, ls-remote or clone name, the URL of "submodule add", and
 *     without a name or with --all those that git takes. Any URL is fine, also a share. Not when an insteadOf of the
 *     repository's own config makes something else of a URL of the network, because the user does not see that.
 *   - NOT ASKED FOR: all else that git goes to. That is the promisor of a partial clone that "args" do not name, which
 *     ANY COMMAND may ask for what is missing (a status, a commit, a checkout); the submodules that "submodule update"
 *     clones, and a pull with --recurse-submodules or submodule.recurse in "env" or the repository's config; the
 *     remotes of nested repositories; and every remote when GIT_ALLOW_PROTOCOL has no "file" or
 *     GIT_PROTOCOL_FROM_USER=0, because git looks at the path before it says no. Here only these pass, as they are
 *     written and as each insteadOf makes them: https://, http://, ssh://, git://, host:path with a host of two
 *     characters or more, and ".". A PATH IS REFUSED, also one on a drive, and so is what a helper gets
 *     (codecommit://). No part of the URL may start with "..", and the path behind "host:" may have no ":" and not
 *     start with "$": git clone tries every URL as a path first.
 * Put "--end-of-options" (for clone and submodule "--") in front of the name: else it is not clear which one is asked.
 *   - A nested remote may also be a path when the remote asked for is one, with all its URLs: on the server that this
 *     one names (//nas/x, file://nas/x), or on a drive (D:/x). The latter only as a full path (none that is relative
 *     and no file:///D:/x) without "..", "~" and a second ":", when a plain folder stands there or nothing (a folder
 *     that is missing passes too), no link and no file, and when neither it nor the same path with ".git" behind it is
 *     in the opened repository, one of its worktrees or one that a nested repository names elsewhere. When both are
 *     on connected drives or shares, a drive counts as the share behind it, and another share of the same server or a
 *     drive whose share is not known is in doubt and refused. The remote asked for is the one that "args" name, or the
 *     default one when they name none. With --all, or when remotes.<name> makes a group of that name, there is no such
 *     one.
 *   - A fetch or pull without a name goes to the default remote, and so does the fetch that git starts in a submodule:
 *     that of the branch that is checked out, else "origin". When HEAD does not tell the branch, that of any branch
 *     counts. Without an "origin" each remote counts, and so it does with fetch.all in the repository's config.
 *   - The other remotes of a submodule count too for a push, for a "submodule update" and a pull that ends in one, when
 *     the .gitmodules is missing or names a URL that may not lead to the network, and when a submodule has one of its
 *     own.
 *   - A push goes into submodules only with --recurse-submodules, with push.recurseSubmodules or submodule.recurse in
 *     "env" or the repository's config, or with GIT_CONFIG_PARAMETERS in "env". It takes them from the commits that it
 *     sends, so then every remote of every nested repository counts, also of one that is no submodule (an ignored
 *     clone). For a fetch and a pull those count only with their promisors when the repository has no submodule: no
 *     .gitmodules, none in the index, nothing in .git/modules, and no submodule.*.active, url or gitdir in its config.
 *   - A remote is known, and an "origin" counts as one, only by config that git reads for certain: .git/config, what it
 *     includes with a plain include.path (none that starts with ~, % or :), and in the opened repository
 *     config.worktree when .git/config itself says extensions.worktreeConfig=true and has a repositoryformatversion of
 *     0 or 1. When any other config, as behind an includeIf, says something about remotes, branches, submodules or
 *     url.*.insteadOf, or when a file stands in .git/remotes or .git/branches, no remote is known: each URL is judged,
 *     each name counts as a path, which is refused when it is not asked for, the remote asked for allows no paths, and
 *     relative URLs of submodules are refused.
 *   - What a submodule is cloned from must stand here before the command starts. So these are refused: clone with
 *     --recurse-submodules, "submodule update" with --recursive and --init, and a pull that ends in a "submodule
 *     update" (also with GIT_CONFIG_PARAMETERS in "env") when the config has submodule.active, as after a clone with
 *     --recurse-submodules, or submodule.<name>.active without a URL beside it. Pull with --no-recurse-submodules, then
 *     update one level at a time.
 *   - fetch.all, submodule.active and the keys above are not seen in the config of the user or the system.
 *   - A relative URL of a submodule is joined with that of the default remote, and the result must lead to the network.
 *     It is refused when it leaves the path of the remote, when it has another "..", when the default remote has no URL
 *     in the repository's config (as "."), and without a remote of the branch when none is called "origin". "submodule
 *     update" (not a pull that ends in one) takes the URL of a submodule from the repository's config when one stands
 *     there that git reads for certain. Then only that one counts, and not the one in .gitmodules.
 *   - A submodule URL host:path is refused when a link with the name of all before the ":" stands in the worktree.
 *   - "submodule update" without a .gitmodules is refused when the index may have a submodule: git takes that of the
 *     index.
 *   - A read with GIT_NO_LAZY_FETCH=1, as in a read environment, asks no promisor when "guard.new" got a git from
 *     2.45.1 on. Older ones do not know the variable, or fetch in spite of it.
 *   - remote add (without --fetch), remove, rename, set-url and get-url ask nobody, so a remote can always be repaired.
 *
 * SETTINGS. Some places only come while git runs, too late for a check. So the core adds these entries to the
 * GIT_CONFIG_PARAMETERS of "env" for every git that passes the guard, behind those that are there: they beat those of
 * GIT_CONFIG_COUNT, and a "-c" in "args" beats them. The host adds none:
 *   - fetch.bundleURI="" and transfer.bundleURI=false. A list of bundles from any server can name \\server\share\x, and
 *     git copies that. A repository that was cloned with --bundle-uri works, and fetches all from its remote.
 *   - lfs.customtransfer.lfs-standalone-file.path=histq-refused, a program that does not exist. The .lfsconfig of a
 *     commit may name a file:// URL, and now git-lfs copies nothing from there or to there, as if that place were
 *     away. Submodules get this too.
 *   - url.https://localhost:1/slash/.insteadOf=/ and url.https://localhost:1/backslash/.insteadOf=\, for
 *     //server/share and \\server\share in a .lfsconfig: git-lfs then asks this computer, where nothing answers at
 *     that port. Git takes them for its own URLs too, but only for one that starts with a separator: not for D:/x, a
 *     relative one or file://. These two are left out only
 *       - for the commands that start neither a filter nor a hook of git-lfs: fetch, ls-remote, remote, config, and
 *         those that open no nested repository (see there), so each URL that is read is the one that stands there,
 *       - for "add -A" and a commit that opens no editor, see below.
 *   - url.//server/.insteadOf=//server/ and the same with \\server\, with those two, for the server of each URL that
 *     starts with two separators and to which the user goes with this command: the longest start of a URL wins, so it
 *     stays as it is. The name is spelled as in that URL, because git compares the case too. With one separator, as in
 *     \x, the whole URL gets such an entry. For a push that is each pushurl, or each url without one, for the others
 *     the first url. When it is not clear which those are, all that it could be must start with one. Also for a URL
 *     in "args", for that of a new submodule or of the remote behind which a relative one stands, for the remote that
 *     git-lfs takes (next entry), and for a server where a nested repository may have a remote, because the user goes
 *     there. None when an insteadOf of the repository changes that URL, and none for \\?\ and \??\, behind which any
 *     server can stand.
 *     Any other URL that starts with a separator, as that of a remote in the user's own config, leads nowhere, and
 *     git fails with "https://localhost:1/slash/" in its message. So does a clone of a relative path from a folder on a
 *     share, because git makes a full one of it.
 *   - For each URL of the remote that git-lfs takes, when all of them are paths, as LFS on a share needs, an agent of
 *     its own, with <n> from 1: lfs.<file URL>.standalonetransferagent=histq-own-<n>, and
 *     lfs.customtransfer.histq-own-<n>.path=git, .args=-c 'lfs.url=<file URL>' -c 'lfs.pushurl=<file URL>' lfs
 *     standalone-file, and .concurrent=false. Git-lfs starts it for that URL and all below it, and it opens that URL
 *     alone, also when git has written another .lfsconfig meanwhile. With them come remote.lfsdefault and
 *     remote.lfspushdefault, both the name of that remote: up to git-lfs 3.8.0 a .lfsconfig may set them, and a name
 *     that is a file:// URL is opened as it is.
 *     That remote is for a clone the URL after "--" (named "origin"), for a push the one that "args" name after
 *     --end-of-options, else that of the branch that is checked out, or "origin", or the only one. Its URLs are for a
 *     push each pushurl, or each url without one, also as each insteadOf of the repository makes them. In doubt there
 *     are no such entries: when the config cannot be read for certain (see REMOTES), says more about where git-lfs goes
 *     (lfs.url, lfs.pushurl, remote.*.lfsurl, lfspushurl, lfsdefault, lfspushdefault, remote.pushDefault,
 *     branch.*.pushRemote), or with "-C" in "args", and none for the root of a drive.
 *   - A git that may not use files (GIT_ALLOW_PROTOCOL without "file") or that the user did not ask for
 *     (GIT_PROTOCOL_FROM_USER other than 1) gets the first five and no more, but the first three for what goes to no
 *     remote: config, the subcommands of remote that ask nobody, and the reads that open no nested repository.
 *   - commit.verbose=false, only for a commit with --file=, -F, -m or --no-edit and else none but --amend, --gpg-sign
 *     and --no-gpg-sign. Such a commit and "add -A" write no file of the worktree, so of git-lfs they start only what
 *     asks for no URL. Both get no insteadOf, so a hook may push to any path. With commit.verbose=2 and nothing to
 *     commit it would show a diff, for which git may write some. A commit that puts back what a merge had stashed
 *     (MERGE_AUTOSTASH) gets what any other command does.
 *   - THE COST: the hooks of the user get all this too. So in a post-checkout or post-merge a "git push backup" fails
 *     when backup is //nas/x.git, but for the server of the remote that git-lfs takes. In a post-commit it works, but
 *     for a commit with other options than those above. No hook can push new LFS objects to a path that is not the
 *     remote that git-lfs takes. And a hook that then checks files out has less to keep git-lfs away.
 *     No LFS objects come from or go to a path in these cases, only with a git that the user starts:
 *       - "submodule add" and "submodule update" of a submodule whose own remote is a path, and any other command of
 *         the superproject that checks it out: only a command in the submodule gets them,
 *       - a remote in a short form of which only an insteadOf in the config of the user or the system makes a path,
 *       - a submodule on no branch that a command of the superproject checks out, when the remote that git-lfs takes
 *         there is a path with another name than any remote of the submodule: git-lfs then looks for that name, and
 *         the objects of an https:// remote do not come either,
 *       - a path with a "%" that is no file:// URL, and before git-lfs 3.8.1 one with a "=" behind one separator.
 *     An insteadOf in the config of the user or the system counts as ever for a URL on a server, but for one that is
 *     shorter than //server/. For a URL with one separator none does.
 *   - NOT STOPPED: a .lfsconfig that names a symbolic link in the worktree, which leads to a server. Git only makes one
 *     with core.symlinks, which Git for Windows leaves off.
 *
 * OTHER REPOSITORIES get the check of an opened one when the command starts a git there:
 *   - those of the alternates, when a remote is asked,
 *   - the worktree that "worktree remove" names with an absolute path, with all nested in it; for another path, or
 *     another "worktree" command than add, list, lock, prune and unlock, every linked worktree.
 */

/*
 * PATH GUARDS: whether something may read or write at a path of a worktree. The path comes from git, the undo journal
 * or a patch, and nobody trusts it. These look at the disk, at each entry by itself from the worktree down, and never
 * go through a link; an answer holds until somebody changes a folder. "cwd", "folder" and the "path" of "paths.kind"
 * are absolute. RULES as in THE GIT ENVIRONMENT; where the disk of Windows is looked at, those of Windows always count.
 * A name of Windows can hold half a character, which JSON cannot. Refuse such a path yourself: with U+FFFD in its place
 * the core would look at another entry.
 *
 * For hc_call:
 *
 *   {"paths.kind": {"path": "/repo/src"}}
 *       reply: {"kind":"missing"}, "file", "folder", "other": a device, a socket, something that cannot be read, or a
 *       relative path; or {"kind":"link","is_windows_symlink":false,"is_folder":true}
 *       A link is one also when it leads nowhere or cannot be read. On Windows it is every reparse point but that of a
 *       cloud drive, a deduplicated and a compressed file, which are what they are without it.
 *       "is_windows_symlink" is true for a true symlink of Windows, which git removes as a link, and false for a
 *       junction, which git takes for a plain folder, and on every other system. "is_folder": whether it is the link of
 *       a folder, which on Windows the link itself says and elsewhere its target; true in doubt.
 *   {"paths.safe": {"path": "src/a.swift", "rules": RULES}}
 *       reply: {"safe":true} when the relative path stays in the worktree and out of every .git: no empty name, "." or
 *       "..", and none that a system may read as .git; by the rules of Windows also no drive, stream or device, and no
 *       name that Windows changes. Looks at no disk, so the rules are those of the request.
 *   {"paths.below_link": {"cwd": "/repo", "paths": ["src/a.swift"], "leaf": false, "rules": RULES}}
 *       reply: {"below_link":[false]}, one for each path in their order: whether git could leave the worktree through
 *       it. So it is when a folder on the way is a link or "other", and when the path is empty or not relative, or has
 *       an empty name or a ".."; a "." and one separator at the end are fine. What is below a missing folder or a file
 *       is not. With "leaf" also when the last name is "other" or the link of a folder, but for a true symlink of
 *       Windows: for a write that replaces what is there. Each folder is looked at once, so ask for many paths at once.
 *   {"paths.checked_folders": {"cwd": "/repo", "path": "src/new/a.swift", "create": true, "rules": RULES}}
 *       reply: {"path":"/repo/src/new/a.swift"}, when "path" is safe and only plain folders stand on the way. "create"
 *       makes the missing ones; without it one may be missing. The last name was not looked at: ask "paths.kind".
 *       Error: "unsafe_path", without fields. Folders made before that stay.
 *   {"paths.reparse": {}}      bytes: the REPARSE_DATA_BUFFER of Windows, on any system
 *       reply: {"kind":"link","target":"..\\a"}, a relative path or one on a drive, as it is stored; {"kind":"plain"}
 *       when it names no other place; {"kind":"refused"} for every other, also a broken one
 *
 * For hc_start, because it looks at every folder below:
 *
 *   {"paths.first_link_in": {"folder": "/repo/libs/a", "allow_true_symlinks": false}}
 *       For a folder that git deletes or replaces as a whole.
 *       final: {"link":"/repo/libs/a/x"}, the first link of a folder in "folder" or below, or a folder that cannot be
 *       read; "folder" itself when it is no plain folder; null without one, also when "folder" is missing.
 *       "allow_true_symlinks": a true symlink of Windows is then none, but for "folder" itself.
 */

/*
 * EDITABLE FILES: a file of the worktree in the editor. All for hc_call; the read and the write wait for the disk, so
 * keep them away from the main thread. RANGE is here a byte field of the JSON. RULES as in THE GIT ENVIRONMENT; on
 * Windows its own always count.
 *
 *   CODEC = "has_bom": false, "line_ending": "crlf" | "verbatim"
 *           How a file becomes the text that is edited, and that text the file again. "has_bom": it starts with the
 *           byte order mark of UTF-8, which the text does not have. "crlf": every line break of the file is CRLF, and
 *           there is one; the text has LF. "verbatim": the text has the line breaks of the file.
 *
 *   {"editable.decode": {}}    bytes: a file
 *       reply: {"text":RANGE,CODEC} and the text. "text" is null when the file is not UTF-8; then CODEC says nothing.
 *   {"editable.encode": {CODEC}}    bytes: the edited text in UTF-8
 *       reply: the bytes of the file. A byte order mark at the start of the text is dropped, and with "crlf" each LF
 *       and each CRLF becomes one CRLF. So a text that nobody edited gives the same file again, but for one that
 *       starts with two marks: it loses one.
 *   {"editable.read": {"cwd": "/repo", "path": "src/a.c", "path_rules": RULES, "limit": 20971520}}
 *       reply: {"data":RANGE,"text":RANGE,CODEC}. "data" are the bytes of the file, the base of the next write. The two
 *       can overlap.
 *       Follows no link below "cwd" and makes nothing. The file is opened once, and what counts is what was opened: on
 *       Windows it must be where "path" says, also when a folder is swapped for a link meanwhile. Only where Windows
 *       cannot tell the place of "cwd", as on some network and virtual drives, nothing is checked behind the open.
 *   {"editable.write": {"cwd": "/repo", "path": "src/a.c", "path_rules": RULES, CODEC, "base": 120}}
 *       bytes: the base, then the edited text in UTF-8. "base" is the length of the first, or null without one: then
 *       whatever is there is overwritten. It must be there.
 *       reply: the bytes written, the base of the next write
 *       Writes a new file beside the old one and then puts it in its place, with its mode, or on Windows its attributes
 *       and access rights. Everything is checked before that and again right before the end. On Windows both files must
 *       be where "path" says, and it is an error when Windows cannot tell. After an error the new file is deleted, but
 *       for "unreadable" 1176 and 1177 of Windows, which stopped halfway: then the old one is gone or has a name that
 *       nobody knows, and the new one, .NAME.NUMBER.tmp with a long NAME cut, stays. Before that the new one is moved
 *       to "path"; when that works it is no error, but the file then has the access rights of its folder.
 *       In the short time between the last check and the end a folder can still be swapped, and a change by somebody
 *       else is lost.
 *
 *   Errors:
 *       "unsafe_path"    as in PATH GUARDS, or something else than a plain folder is on the way
 *       "missing"        the file or a folder on the way; only for the read
 *       "symlink"        the file is a link, on Windows also a junction
 *       "not_regular"    a folder, a device, a pipe
 *       "too_large" {size}    more than "limit" bytes, as far as they were seen
 *       "binary"         a zero byte in the first 8000 bytes, of what would be written for the write
 *       "not_utf8"       only for the read
 *       "unreadable" {code}    any other error of the system, errno or GetLastError(); 0 without a number
 *       "modified"       only for the write: the file is not the base any more
 *       "deleted"        only for the write: the file or a folder on the way is gone
 */

/*
 * THE COMMIT SEARCH finds the commits of a log by message or hash. All for hc_call, "search.add_log" also for hc_start.
 * It keeps its own copy of the messages, so the log can be released.
 *
 *   {"search.new": {"rules": RULES, "limit": 268435456}}         reply: {"handle":7}
 *       An empty search. RULES as in TEXT CALLS. "limit" is optional: the most bytes the folded messages may take.
 *   {"search.add": {"handle": 7}}       bytes: COMMIT_TEXTS
 *       reply: {"len":500,"truncated":false}
 *       Adds the next commits of the log; "len" counts all of them. The first that does not fit in the limit or in
 *       memory makes the search "truncated": neither it nor any later one is added, by this call or another. A call
 *       cannot be cancelled, so send a few thousand at a time.
 *   {"search.add_log": {"handle": 7, "log": 8}}                  reply: as above
 *       Adds all commits of a version (THE LOG): 0.1 to 0.4 s for a million, 1 to 2 s when none is plain ASCII.
 *       The same request for hc_start can be cancelled, and its final message is this reply. After "cancelled" the
 *       search is as it was before: nothing was added. A cancel is not noticed while the add waits for finds.
 *   {"search.find": {"handle": 7, "query": "fix parser"}}
 *       reply: no JSON; i32 position[...], in the order the commits were added, each once.
 *       The message (subject and body) has every word of the query, in any order and also inside a longer word; or the
 *       query is 4 or more hex digits, and the hash has them anywhere. Spaces, tabs, line breaks, "-", "_" and "/" all
 *       separate words. None for an empty query. 1 to 30 ms for a million commits.
 *
 *   COMMIT_TEXTS = u32 commit count | { TEXT hash | TEXT subject | TEXT body }[commit count], nothing behind them
 *   TEXT         = u32 length in bytes | UTF-8, the hash in lowercase hex digits
 *                  The hashes have the length of the first one: a longer one is cut.
 *
 * Finds on one handle can run at the same time, on several threads. An add waits for them, and they for it. Damaged
 * COMMIT_TEXTS are an "invalid_message" and add nothing.
 */

/*
 * THE WRITE LANE. One lane for each repository runs its writes one at a time, in the order they entered.
 *
 *   {"lane.new": {}}                    hc_call, reply: {"lane":3}
 *   {"lane.enter": {"lane": 3}}         hc_call, reply: {"ticket":9,"ready":true}
 *       Takes the place behind all others, at once, so the order of the calls is the order of the writes. When "ready"
 *       is true the ticket has its turn already, and there is nothing to wait for.
 *   {"lane.wait": {"ticket": 9}}        hc_start, final: {}, when the ticket has its turn
 *       "cancelled" after hc_cancel, also when the turn came at the same moment. The ticket keeps its place, so
 *       release it.
 *       "no_handle" when the ticket is released, before or during the wait.
 *
 * The ticket is the host's from "lane.enter" on, whatever became of the wait. hc_release gives it back, in any state: a
 * ticket that waits leaves the lane, one that has its turn ends it, and the next one gets its turn. A ticket that is
 * never released blocks the lane for good. Release it when the write has ended (after its final event), once and on
 * every path. A lane can be released while it has tickets: they keep their order.
 */

/*
 * OPERATIONS: what the app does to a repository. Each is one request for hc_start that runs several gits.
 *
 *   REPO = "git": GIT,                      "cwd" is the worktree or a folder in it
 *          "journal": "/data/undo/a.json",  the file of its undo history, absolute; null when nothing is recorded
 *          "limits": LIMITS,
 *          "rules": {"path": "posix" | "macos" | "windows",     as in THE GIT ENVIRONMENT
 *                    "links": "inside" | "refuse",      "refuse": git writes nothing below a link; "inside": git is
 *                                                       trusted to stay in the worktree
 *                    "directory_renames": true,         whether a merge may move a file along with its folder
 *                    "autostash_config": true,          whether merge.autoStash and rebase.autoStash count in a merge, a
 *                                                       rebase and a pull
 *                    "listed_remotes": false,           whether a remote must be one that git lists, or may be written
 *                                                       as git takes it; an op that says so asks for one always
 *                    "protocol_from_user": true}        whether git may use the protocols that it allows only a user
 *          These four stand beside the keys of the op itself. Every key must be there, also one that is null.
 *   LIMITS = {"file": 8388608, "entry": 2097152, "content_paths": 20000, "entries": 50}
 *          What a save of the history keeps: the bytes of the file and of a new entry, the paths of a discard or a
 *          stash, and the entries. The first three are null without a limit, and mean nothing to a read, which takes
 *          up to 256 MB. "entries" also counts for a read: it gives the last ones to undo and the last ones to redo.
 *
 * THE LANE. An op that writes needs the turn in THE WRITE LANE: enter before hc_start, and release after the final
 * event. One that only reads needs none.
 *
 * TIME. "timeout_ms" is for each git that only reads; one that writes gets 600 s when it says less. Those that go to a
 * remote have the limit of NETWORK instead.
 *
 * AFTER A CANCEL the op still puts back what it had moved and records what it did. The gits for that are not stopped:
 * each has 30 s when it reads and 600 s when it writes, whatever "timeout_ms" says. So the final event can come late,
 * and be the reply of an op that was done already, or an error of its own instead of "cancelled". Believe it.
 *
 *   {"repo_state.read": {REPO, "conflicts": true, "labels": true}}
 *       final: {"operation":"merge","conflicted_paths":["src/a.c"],"labels":{"a":"main","b":"topic"}}
 *       "operation" is what git is in the middle of: "merge", "rebase", "cherryPick", "revert", "am" or null. The paths
 *       are from the top of the worktree, each once; a stash can leave some without an operation. "labels" is what the
 *       two sides of a conflict are called, names of branches and subjects of commits of the repository. Both take gits
 *       of their own: when not asked for, the paths are [] and the labels null. Only reads.
 *
 *   {"ops.is_ancestor": {REPO, "ancestor": "main", "descendant": "topic"}}
 *       final: {"is_ancestor":true}, also when both are the same commit. Any revisions; one that git does not know is a
 *       "git_failed". Only reads.
 *
 * The ops from here on write, and record what they do in the journal. Each ends with {}. A name, a path or a revision
 * is never taken for an option or a pattern. PATHS = ["src/a.c"], from "cwd" on: files, or folders for all in them.
 * SIGNING = "default" (as commit.gpgSign says) | "sign" | "no_sign". A message is the byte section, UTF-8, as it is.
 *
 *   {"ops.stage": {REPO, "paths": PATHS}}      also what is deleted; "paths" null: all in the worktree
 *   {"ops.unstage": {REPO, "paths": PATHS}}    the same
 *   {"ops.commit": {REPO, "signing": SIGNING}}                          bytes: the message
 *   {"ops.amend": {REPO, "has_message": true, "signing": SIGNING}}      bytes: the message; false: the old one stays
 *   {"ops.edit_message": {REPO, "commit": "<hash>", "signing": SIGNING}}    bytes: the message
 *       Only of the commit that HEAD is on, else git refuses. Runs no hook, and leaves the index as it is.
 *   {"ops.checkout": {REPO, "target": TARGET, "autostash": "none" | "carry" | "stash"}}
 *       TARGET = {"branch": "main"} | {"tracking": {"branch": "origin/topic", "name": "topic"}} | {"commit": "v1"}
 *       "tracking" makes the local branch "name"; "commit" is any revision, and HEAD is on no branch then.
 *       "autostash": "carry" lets the changed files go along, and git refuses when they do not fit. "none" is the same
 *       for a caller who knows that nothing has changed. "stash" stashes them first, also untracked ones, and puts them
 *       back after it; see "autostash_kept". "unsupported" with "stash" while another operation has stopped, even when
 *       nothing has changed: the stash would end a merge.
 *   {"ops.checkout_files": {REPO, "paths": PATHS, "revision": "v1"}}
 *       Writes them as the revision has them, to the index too, over what has changed. Not recorded. "unsupported" for
 *       "-" and "@{-1}".
 *   {"ops.create_branch": {REPO, "name": "topic", "from": "v1", "checkout": true}}
 *   {"ops.rename_branch": {REPO, "name": "topic", "new_name": "other"}}
 *   {"ops.delete_branch": {REPO, "name": "topic", "force": false}}      false: git refuses one that is not merged
 *   {"ops.create_tag": {REPO, "name": "v1", "at": "main", "has_message": true}}    bytes: the message; false: none
 *       Git leaves out the lines of it that begin with a "#".
 *   {"ops.delete_tag": {REPO, "name": "v1"}}
 *
 * What moves the current branch. A conflict is a "git_failed" of the class "conflict": then the operation has stopped,
 * and "ops.sequencer" goes on with it or takes it back. A "revision", a "commit" and "onto" are any revision.
 * HEAD_NAME = "refs/heads/main" | "HEAD" (on no branch) | null (asks nothing). When HEAD is on another one by now the
 * op fails with "head_moved", and nothing has changed.
 * MAINLINE = 1 | null: the number of the parent that a merge is compared with, from 1 on. Git refuses a merge without.
 *
 *   {"ops.merge": {REPO, "revision": "topic", "mode": "fast_forward" | "fast_forward_only" | "no_fast_forward" | null,
 *                  "expected_head": HEAD_NAME}}        "mode" null: as the config says
 *       With "refuse" this, "ops.fast_forward" and a merge of "pull.run" are "unsupported" when "mergeOptions" of the
 *       branch in the config, or "pull.octopus" for a pull of more than one branch, could lead git to other files than
 *       the core has looked at: a strategy but "ort", "recursive" and "resolve", an option of a strategy, an
 *       auto-stash, and all that the core does not know, such as a short form or a quote. "--no-ff", "--log",
 *       "--signoff" and the like stay.
 *   {"ops.fast_forward": {REPO, "branch": "main", "source": "refs/remotes/origin/main"}}
 *       Moves the local branch, also one that is not checked out, unless commits would be lost. "source" is the full
 *       name of a ref, else "invalid_name" with "branch". Not recorded.
 *   {"ops.rebase": {REPO, "onto": "main", "autostash": true}}
 *       "autostash": the changes of tracked files are stashed first and put back at the end. All of it goes through, or
 *       it is taken back and "rebase_would_conflict" says why; see "autostash_kept" too. "unsupported" with true while
 *       another operation has stopped. When there is nothing to stash, and with false, a conflict stops the rebase.
 *       With "rebase.backend" = "apply" in the config git would write through a link that it does not have itself, so
 *       "path_inside_link" refuses it for such a commit also with "links": "inside".
 *   {"ops.cherry_pick": {REPO, "commits": ["<hash>"], "mainline": MAINLINE}}      in this order; "unsupported" for []
 *   {"ops.revert": {REPO, "commit": "<hash>", "mainline": MAINLINE}}
 *   {"ops.reset": {REPO, "revision": "v1", "mode": "soft" | "mixed" | "hard", "expected_head": HEAD_NAME}}
 *       "soft" keeps the index and the files, "mixed" the files; "hard" throws away what has changed in tracked files,
 *       and an undo brings it back. It also deletes untracked and ignored files in the place of what "revision" has.
 *       An undo brings those back too, but not when they are too many for the "limits" or in a repository, nor a file
 *       in the place of a submodule or those in the place of a link.
 *   {"ops.sequencer": {REPO, "operation": OPERATION, "step": "continue" | "abort" | "skip"}}
 *       OPERATION as "repo_state.read" tells it; "no_operation" for null. "skip" goes on without the commit or patch
 *       that it stopped on, "unsupported" for a merge. What is completed is recorded as the one operation that had
 *       stopped. An abort is not recorded, and forgets what was kept of it. With "refuse" these are "unsupported" too:
 *       an op that has stopped in a way that cannot be read, or that goes on with a merge strategy other than "ort",
 *       "recursive" and "resolve", or with the merge option "subtree". An "am", and a rebase of "git rebase --apply",
 *       is checked with "inside" too: "path_inside_link", and "unsupported" for one that cannot be read.
 *
 * What throws changes away. When there is an entry, an undo brings all of it back. The apps ask first, since not every
 * discard has one, see below.
 *
 *   {"ops.discard": {REPO, NETWORK, "paths": PATHS}}
 *       Puts the files back to what is staged; an untracked one stays. Then it puts the submodules in "paths" that are
 *       checked out back on the commit that is staged, as "submodule.update" does with "restoring", and not those in
 *       them. Only that can go to a remote. A submodule is one only by its own path, not by that of a folder around it.
 *       "submodules_failed" is about those alone, also one whose ".git" is no repository: the files are discarded and
 *       recorded by then, and all other submodules are back. After a cancel, or when the files failed, no submodule has
 *       moved.
 *   {"ops.discard_all": {REPO, "untracked": true, "unstaged_only": false}}
 *       All changes, staged or not, in the whole worktree. "unstaged_only": what is staged stays, and only the folder
 *       "cwd" counts. "untracked": also the untracked files, but not the ignored ones, in the folder "cwd". A file that
 *       only a change of a ".gitignore" ignores stays.
 *   {"ops.remove_untracked": {REPO, "paths": PATHS}}
 *       Deletes them, and folders with all untracked files in them. A tracked, an ignored or a missing file and a
 *       repository stay, without an error.
 *
 *   Git deletes what is in the way of a file that it writes, such as a folder with ignored files. That is recorded too.
 *   When any of them fails or is cancelled halfway, the entry is there all the same, and an undo brings back what is
 *   gone by then. That undo is refused as long as a file is half there, as when git was killed, and when a file and a
 *   folder had changed places; it works once a hard reset is done. Nothing is recorded when nothing has changed.
 *
 *   Without an entry, and with no word of it in the reply, these run: any discard while a merge, a rebase, a
 *   cherry-pick, a revert or an "am" has stopped; one of tracked files when git cannot save them, as with a conflict, a
 *   file of "add --intent-to-add", a folder that is a link now, or before the first commit; more than "content_paths"
 *   files, or an entry over "entry", see LIMITS; all of a discard that has an untracked file with a name that Windows
 *   cannot have, there; and any without a "journal", or with one that cannot be read.
 *
 *   Refused with "unsupported" before anything has changed, with a "journal" or without: a file where a submodule was;
 *   a repository, or a folder with one, where a file was; the changes of a file that git was told to overlook
 *   ("update-index --assume-unchanged"); a ".git" that is no repository in an untracked folder that goes as a whole;
 *   and what is in the way of a file when it gets no entry. With "untracked" also a folder in the place of a staged
 *   file, when it has a ".git" in it, when a ".gitignore" has changed too, or when a new submodule is staged that has
 *   files in its folder. "unsafe_path" for a path with "..", an empty name or a .git in it, and for one of the index
 *   that leads out of the worktree. With "refuse" "path_inside_link" for one below a link, for a ".." and an empty name
 *   in "paths" too, and for the first file of the index in a folder that is a link now when untracked files go there. A
 *   cancel before the first change ends the op too, also while it is being recorded.
 *
 * Stashes. All worktrees share them, so each is named by its commit, whatever its number is by now:
 * "stash_not_found" when no stash has this commit any more.
 *
 *   {"ops.stash_push": {REPO, "message": "Later" | null, "paths": PATHS | null}}
 *       With untracked files, but not with ignored ones; "paths" null: all in the worktree. Git keeps the whole index
 *       in the stash either way. Also ends with {} when there was nothing to stash. "autostash_kept" when it failed
 *       after it had stashed something, and when it ended a merge for which git held other changes, which "hash" names then.
 *       "unsupported" on Windows for more paths than a command line there holds.
 *   {"ops.stash_apply": {REPO, "hash": "<hash>", "pop": false}}
 *       final: {"applied":true,"undoable":true}. "applied" false: it left conflicts, and also a pop keeps the stash.
 *       "undoable": it was recorded; not when something else has changed too. "pop" drops the stash once it is applied.
 *       What was staged comes back as a plain change. An error when git refused: the stash is still there. When an
 *       untracked file of it was in the way, git has written the other ones already, and nothing is recorded.
 *   {"ops.stash_drop": {REPO, "hash": "<hash>"}}
 *   {"ops.stash_restore_file": {REPO, "hash": "<hash>", "path": "src/a.c", "untracked": false}}
 *       Writes this file as the stash has it over the one in the worktree, or removes it when the stash has none. The
 *       index stays. "untracked": the stash has it among the untracked files. Not recorded.
 *
 * Patches, which may come from anywhere. The patch is the byte section, up to 20 MB: "patch_too_large", "not_text" and
 * "no_diff" as in DIFFS AND PATCHES. One that names a file below a link is refused with "path_inside_link", also with
 * "links": "inside": git would write through the link.
 *
 *   {"ops.apply_patch": {REPO}}    bytes: a diff, or mails
 *       final: {"outcome":"applied" | "merged" | "conflicts"}. "applied": nothing is staged. When the patch does not
 *       fit git merges it: "merged" is staged, "conflicts" too but for the files in conflict. Not recorded.
 *   {"ops.apply_mail": {REPO, "count": 2}}    bytes: mails, as "patch_file.commits" writes them; "count": for the title
 *       Makes a commit of each. A conflict stops it as it stops a cherry-pick, with the operation "am". When a patch
 *       does not fit and leaves no conflict all of it is taken back, and the error of git says why. After a cancel it
 *       can have stopped too.
 *
 * Interactive rebases. Read the rows, let the user arrange them, and run them.
 *
 *   {"rebase.todo": {REPO, "commits": {"from": "<hash>"}
 *                                   | {"onto": {"commit": "<hash>", "name": "main"}}
 *                                   | {"squash": ["<hash>", "<hash>"]}}}
 *       final: {"base":"<hash>" | null,"title":"Squash 2 commits","rows":[{"commit":"<hash>","subject":"Fix",
 *               "message":"Fix\n\nWhy\n","action":"pick","new_message":null}]}
 *       "from": this commit and all after it. "onto": what HEAD has and "commit" lacks, also by its change; "name" is
 *       for the title. "squash": from the oldest of these on, in any order; they become one, with all their messages.
 *       The oldest row comes first. "base" null: from the first commit of all on. Only reads.
 *   {"ops.rebase_todo": {REPO, "base": "<hash>" | null, "title": "Squash 2 commits", "folder": "/tmp/a",
 *                        "rows": [{"commit": "<hash>", "action": ACTION, "new_message": "Fix\n" | null}]}}
 *       final: {"outcome":"done"}, or "autostash_pending": it stopped, on a conflict, a cancel or a timeout too, and git
 *       holds the user's changes until it goes on or is taken back. Without changes to hold a conflict is an error, and "done" can also
 *       be a stop at an "edit".
 *       ACTION = "pick" | "reword" | "edit" | "squash" | "fixup" | "drop". The rows are those of "rebase.todo", in any
 *       order, and none may be missing. "new_message" is for the commit that the row ends up in, and the last one of
 *       those that become one commit counts; null: as git does it.
 *       "folder" is an absolute path of an empty folder that only the user can write to, and no link. The core puts the
 *       messages there, and git reads them when it comes to them: keep it until no rebase is in progress.
 *
 * The remotes in the config. None of these asks a remote, and none is recorded. "invalid_name" with "remote_url" for a
 * URL that is empty, begins with a "-" or has a control or format character: its "value" has no user and password.
 *
 *   {"remote.add": {REPO, "name": "origin", "url": "https://example.com/a.git"}}
 *   {"remote.remove": {REPO, "name": "origin"}}      its remote-tracking branches go too
 *   {"remote.rename": {REPO, "name": "origin", "new_name": "upstream"}}
 *   {"remote.set_url": {REPO, "name": "origin", "url": "https://example.com/a.git"}}
 *   {"ops.set_upstream": {REPO, "branch": "main", "upstream": "origin/main"}}
 *
 * What goes to a remote. None of these is recorded.
 *
 *   NETWORK = "network": {"env": {...},                  the environment of a write, for a git without a token: no
 *                                                        variable of it may carry one
 *                         "base": {...},                 as in "git_env.build", which the core uses itself
 *                         "profile": PROFILE,            or null
 *                         "credentials": [CREDENTIAL],   all accounts of the profile, or []
 *                         "platform": PLATFORM,          PROFILE, CREDENTIAL and PLATFORM as in THE GIT ENVIRONMENT
 *                         "timeout_ms": 600000,          for all gits of the op that go to a remote together, with
 *                                                        what the gate takes; for submodules see there. 0 is no
 *                                                        time at all.
 *                         "hooks_folder": "/tmp/HistqHooks-1"}      for a push, see there; null in other ops
 *          Every key must be there. The remote is one that git lists; without "listed_remotes" in the rules only for a
 *          fetch but "fetch.refspec", and for a list of tags. The core asks the gate of "git_env.network_token" right
 *          before each git that goes to a remote, and gives this one git the tokens of the hosts that it reaches. Every
 *          other git, and all when the gate says no, gets none. No trace that "base" asks for (GIT_TRACE*,
 *          GIT_CURL_VERBOSE), or the config of the user (trace2.*), is written with a token, and "stderr_tail" has
 *          "***" for each. "ask_pass_missing": with a token, and in what nobody clicked, when PLATFORM has no
 *          "ask_pass". No git goes to the remote then.
 *
 *   {"fetch.all": {REPO, NETWORK, "prune": true}}
 *       Fetches the remotes of "fetch.remotes", one after the other. One that fails does not stop the others:
 *       "remotes_failed", or the error itself when the repository has only this one. After a cancel, or an
 *       "ask_pass_missing", the remotes before stay fetched.
 *   {"fetch.remote": {REPO, NETWORK, "remote": "origin", "prune": true}}
 *       For both: "remote_group_loop" when the config has a group of remotes with such a name (remotes.<name>) that
 *       leads back to itself. Then nothing was fetched.
 *   {"fetch.tag": {REPO, NETWORK, "remote": "origin", "tag": "v1"}}
 *       Fetches this tag and nothing else. "git_failed" with "non_fast_forward" when another one has the name here.
 *   {"fetch.background": {REPO, NETWORK, "prune": true}}
 *       final: {"tags":TAGS}, and TAGS = {"origin":{"v1":"<hash>"}}. As "fetch.all", for a fetch that nobody clicked:
 *       only over ssh, https and git, without hooks, and with no helper but the user's own. Then the tags that each
 *       remote has, by name, with the commit of an annotated one. A remote is missing there when it did not say in
 *       time, or when a push to it goes elsewhere.
 *       A remote with the name of a group is left out. Every failure is a "remotes_failed", also that of the only
 *       remote, and the error in it is always one of a git. "repo_sets_network_config" as in
 *       "git_env.credential_helpers": nothing was fetched.
 *   {"fetch.refspec": {REPO, NETWORK, "remote": "origin", "refspec": "pull/12/head:pr/12"}}
 *       Fetches one ref, whose name can leave out "refs/", into a local branch. A branch that is there only moves
 *       forward: else "git_failed" with "non_fast_forward". "invalid_name" with "refspec" when it is not of this form,
 *       has a "+" or a pattern, and with "branch" when only the branch is no good name.
 *   {"fetch.prune_branch": {REPO, NETWORK, "remote": "origin", "branch": "topic"}}
 *       final: {"pruned":true}. Deletes the remote-tracking branch when the remote has no branch "topic" any more, as
 *       after a merge there. false: the remote has it, or nothing of it was here. No other branch is looked at.
 *   {"fetch.pull_request": {REPO, NETWORK, "remote": "origin", "source_branch": "topic", "target_branch": "main",
 *                           "source_commit": "<hash>", "target_commit": "<hash>"}}
 *       final: no JSON fields, and the bytes are the diff of git, from where the two parted to the source: names begin
 *       with "a/" and "b/", and a submodule is its two commits. It fetches the two branches, but no ref and not
 *       FETCH_HEAD changes. Whole hashes, else "invalid_name" with "object_id". "pull_request_changed" when one of the
 *       commits did not come, "no_common_history" when nothing is before both.
 *       For this and "fetch.prune_branch" nobody chose the remote in this moment: without "protocol_from_user" in the
 *       rules git takes none that is a folder.
 *   {"fetch.remotes": {REPO}}
 *       final: {"remotes":["origin"]}, all but those with "skipFetchAll" in the config. Without NETWORK: only reads.
 *   {"remote_tags.read": {REPO, NETWORK, "remote": "origin"}}
 *       final: {"tags":{"v1":"<hash>"}}, or null when a push to this remote goes elsewhere: then nobody asked it.
 *       Changes nothing here, so it needs no turn in the lane.
 *   {"remote_tags.background": {REPO, NETWORK}}
 *       final: {"tags":TAGS}, what "fetch.background" gives, without a fetch. A remote that fails is only missing.
 *       Needs no turn either.
 *
 * Pulls. None is recorded: no undo takes back what was fetched. A "pending" of the history stays as it was.
 *   MODE = "fast_forward" (with a merge when it must) | "fast_forward_only" | "rebase", whatever the config says
 *
 *   {"pull.run": {REPO, NETWORK, "mode": MODE, "autostash": true, "plain_pull": false}}
 *       final: {"outcome":"done"}, or {"outcome":"autostash_pending"}: a conflict, a cancel or a timeout has stopped
 *       the merge or the rebase, and git holds the changes of the user until it goes on or is taken back. That is no
 *       error, but the repository is in the middle of an operation.
 *       Into the current branch, what the config says that it follows. A fetch, which alone can have a token, and then
 *       a merge or a rebase of what came, in the environment of GIT. "plain_pull": one "git pull" where git needs no
 *       token, "links" is "inside", and the rebase does not work with patches ("rebase.backend" = "apply").
 *       "autostash" as in "ops.rebase", but a conflict stops the op. With false only the config can ask for one, and
 *       only with "autostash_config" in the rules. After any error the fetch can have been done: the remote-tracking
 *       branches have moved, and "path_inside_link", "unsupported" and "invalid_name" say that nothing else has. A
 *       "git_failed" with "conflict" has stopped as in "ops.merge" and "ops.rebase". "autostash_kept": the pull is
 *       done, or it has failed or was cancelled: read the state again. "git_failed" with "other" and git's own words
 *       when HEAD is on no branch, the branch follows nothing, or what it follows is gone. "remote_group_loop"
 *       as above, for the one "git pull" only with "fetch.all" in the config. "submodule.recurse" counts only there.
 *   {"pull.branch": {REPO, NETWORK, "branch": "topic", "remote": "origin", "remote_branch": "topic", "mode": MODE,
 *                    "git_version": [2,54,0]}}
 *       Into a local branch that no worktree has checked out, else "git_failed" with "other", before the fetch. No file
 *       and no index changes. The branch moves last, and only when it is where it was. A merge or a rebase is made in
 *       memory: "pull_would_conflict" when it does not fit, and "pull_needs_checkout" for what git does only in a
 *       worktree. "git_failed" with "non_fast_forward" for "fast_forward_only" when both have commits. After an error
 *       the branch is where it was, and the remote-tracking branch can have moved. After a "cancelled" of the last git
 *       the branch can have moved too. "git_version": what "git.find" gives; null, or left out: git is asked when it
 *       counts.
 *
 *   A push needs a "hooks_folder" as soon as there is a credential, else it is an "invalid_message". With a token the
 *   hook of "git_env.pre_push" goes there. On Unix it is an absolute path where nothing is: the core makes the folder
 *   and removes it before the final event. On Windows the host makes it, empty, no link, and with what is made in it
 *   for the user alone, a new one for each op, and removes it after the final event. "disk" when this is not so, and
 *   then git did not start.
 *   A push that git ended well is done, also when a cancel or the end of the time came before the op ended: the final
 *   event says so. After an error, above all a "cancelled" or a "timeout", the remote can have it all the same: fetch
 *   to see.
 *
 *   {"push.branch": {REPO, NETWORK, "remote": "origin", "branch": "main", "remote_branch": "topic" | null,
 *                    "set_upstream": true, "lease": "<hash>" | null}}
 *       "remote_branch" null: the same name. With "lease" the branch there is replaced, whatever it is, but only while
 *       it is on this commit: a whole hash, else "invalid_name" with "object_id". "git_failed" with "non_fast_forward"
 *       when the remote has other commits.
 *   {"push.mirror": {REPO, NETWORK, "remote": "origin"}}
 *       Makes every ref there what it is here, and deletes those that are not here. Only when the user said so.
 *   {"push.tag": {REPO, NETWORK, "remote": "origin", "tag": "v1"}}
 *   {"push.delete": {REPO, NETWORK, "remote": "origin", "kind": "branch" | "tag", "name": "topic"}}
 *       Also ends with {} when the remote has none by now.
 *   {"push.rename_branch": {REPO, NETWORK, "remote": "origin", "name": "topic", "new_name": "other"}}
 *       Two pushes: "other" there becomes what the last fetch found on "topic", then "topic" there is deleted. After an
 *       error, also a "cancelled", both can be there. "invalid_name" when the names are the same.
 *
 * A clone has no repository yet, so this one has neither REPO nor NETWORK.
 *
 *   {"clone.run": {"git": GIT, "url": "https://example.com/a.git", "folder": "/work/a", "refuse_existing": true,
 *                  "timeout_ms": 3600000}}
 *       items: as those of "git.stream", which are what git says of its progress. All come before the final event.
 *       final: {}
 *       GIT has the finished environment of a clone from "git_env.build", with a token when the gate gave one. Its
 *       "cwd" must exist, such as the folder where the new one goes. "folder" is absolute. "timeout_ms": 1 h when left
 *       out, none when null, and 0 is no time at all; that of GIT means nothing. "invalid_name" with "remote_url" as in
 *       "remote.add". "refuse_existing" true: "folder_exists" when anything is at "folder", also an empty folder or a
 *       link, and git did not start. The core makes the folder, and after any failure, also a cancel, it removes it,
 *       but only when it is surely still that one. false: git decides, and takes an empty folder; the core removes
 *       nothing.
 *       "clone_left" says what is still there, when nothing was at "folder" before. Without it nothing is left. What is
 *       in a folder that was there before is not told.
 *
 * Two more without REPO. The "timeout_ms" of GIT counts only as said here. Its args go to each git: send none.
 *
 *   {"init.run": {"git": GIT, "folder": "/work/a", "protected": PROTECTED}}
 *       PROTECTED = {"home": "C:\\Users\\me" | null, "roots": ["C:\\Windows"], "exact": ["C:\\ProgramData"]} | null
 *       final: {}. Makes a repository in "folder", which is made when only that one is missing. Files in it stay, and
 *       one that is a repository already stays as it is. GIT has the environment of a write, its "cwd" means nothing,
 *       and its "timeout_ms" counts: leave it out for no limit. Take the turn in the lane that the folder will have.
 *       "init_refused" before git runs, and nothing was made: the folder is "home", one of "exact", one of "roots" or
 *       below it, a root, no full path, on a server or a device, or without the folder that should hold it. It is
 *       looked at as given, in its full form, and with its links followed; where a link leads to a server or nowhere,
 *       git decides. A path that is itself one of a server or a device is refused before anything there is touched. A
 *       path in PROTECTED that is not a full one on a drive means nothing. With null nothing is refused.
 *       After a cancel or a timeout a part of .git can be there.
 *   {"demo.create": {"git": GIT, "parent": "/data/demos", "dates": ["1700000000 +0100", ...]}}
 *       final: {"folder":"/data/demos/demo-0a1b2c3d","repo":"/data/demos/demo-0a1b2c3d/histq-demo"}
 *       Makes the repository of the tour in a new folder in "parent", which is absolute and made when it is missing:
 *       branches, a merge, a tag, a stash, a linked worktree beside it, and changes. "dates" are those of its 18 steps
 *       in their order, each "<unix seconds> <+hhmm>", with seconds from 100000000 on. GIT has any environment: the
 *       core takes all variables of git out, and git sees no config, hook or home of the user. Its "cwd" and
 *       "timeout_ms" mean nothing: each git has 30 s. Needs no turn in the lane.
 *       After any failure, also a cancel, the new folder is gone again; when the system does not let it go,
 *       "demo.sweep" takes the rest. "parent" stays. A cancel that comes too late gives the reply: then the demo is
 *       there, and the host removes it. Give "parent" with its links resolved: below a link a demo is made, but
 *       "demo.remove" and "demo.sweep" refuse it.
 *
 *   {"ops.check_name": {REPO, "kind": "branch" | "tag" | "remote", "name": "topic"}}
 *       final: {"valid":true}, whether a new one may have this name. Runs no git, needs no turn, and records nothing.
 *
 * Files. Only "ops.resolve" is recorded.
 *
 *   {"ops.resolve": {REPO, "path": "src/a.c", "delete": false}}      bytes: the file, as it is
 *       Resolves a file in conflict: writes it, or with "delete" deletes it, and stages that. Without bytes the file is
 *       empty; "delete" with bytes is an "invalid_message". Folders that are missing are made. Recorded only while an
 *       operation has stopped and both sides have the file: git cannot bring other conflicts back.
 *       A cancel counts until the file is written, and then the rest is done too. When git cannot stage it, for one
 *       because of an index.lock, that is the error, and the file is written and still in conflict.
 *   {"ops.merge_tool": {REPO, "path": "src/a.c", "tool": "vimdiff" | null}}
 *       Runs git mergetool, which stages the file when the tool says that it is resolved, and may leave PATH.orig.
 *       null or "": the tool that git picks. It has no time limit. A tool gets the "env" of GIT and no more, so on
 *       Windows add there what programs need, such as ProgramFiles.
 *   {"ops.ignore": {REPO, "pattern": "/a.c", "file": "gitignore" | "info_exclude"}}
 *       Adds the line to the .gitignore at the top of the worktree, or to info/exclude in git's folder, which all
 *       worktrees share. What is in there stays as it is, also when somebody else changes it meanwhile: that is an
 *       error. "unsupported" for a pattern that is empty or has a line break of any kind.
 *   {"ops.optimize": {REPO}}      writes git's commit graph. Needs no turn, and has no time limit.
 *
 * "ops.resolve", "ops.ignore" and "ops.write_conflict" below write as "editable.write" does, but any bytes, and a new
 * file gets the mode of any new file. Nothing here goes through a link, whatever "links" says. A link in the place of
 * the file is an "unsafe_path", but for a conflict with "links" "inside": there the link itself goes. A folder in its
 * place is an error and stays.
 *
 * Worktrees. None of these is recorded.
 *
 *   {"worktree.add": {REPO, "path": "/work/a", "source": {"branch": "main"} | {"commit": "<hash>"},
 *                     "new_branch": "topic" | null}}
 *       "path" is absolute, its folder is there, and it is not. "branch" is the short name of a local one, "commit" 4
 *       to 64 digits. With "new_branch" the worktree is on that one, which starts there; else on "branch", or on none.
 *       "links" "refuse": also no link on the way to "path".
 *       After an error the new branch can stay. After a cancel or a timeout also a part of the folder can, and when a
 *       hook of the user fails, the whole worktree is there.
 *   {"worktree.remove": {REPO, "path": "/work/a", "force": false}}
 *       "path" as "worktrees.read" gives it; on Windows each separator may be "/" or "\\". Git deletes the folder with
 *       all that is ignored in there. "force" also deletes changes and untracked files: only when the user said so. Git
 *       still refuses one that is locked. Never removed are the main worktree, the one that "cwd" is in, one that is a
 *       link, and one with another worktree of the repository in it; with "links" "refuse" also one with a link of a
 *       folder in it. The main worktree counts where "worktrees.read" has it: with a git folder elsewhere (git init
 *       --separate-git-dir, a submodule, a .git that is a link) that is the git folder, so a main checkout in the
 *       folder to remove is only seen when "cwd" is in it.
 *       When git refuses, as for changes or a lock, nothing has changed. After a cancel or a timeout a part of the
 *       files can be gone; git still lists the worktree, unless it was done with them. When a file cannot be deleted,
 *       such as one that another program has open on Windows, the error is also that of a git, but git has forgotten
 *       the worktree, and the rest of the folder stays for the user to delete. So read the worktrees again after
 *       every error.
 *   {"worktree.prune": {REPO}}    git forgets the worktrees whose folder is gone
 *       For both: "path_inside_link" when "worktrees" in git's folder or an entry of it is a link of a folder; with "links"
 *       "refuse" also one further below. Through one git would delete a worktree of another repository, or what that one
 *       knows of it.
 *
 * Submodules. None of these is recorded. "cwd" is the top of the worktree, and each path is that of a submodule from
 * there, with "/" on Windows too. What .gitmodules says comes with the repository: a name, path or URL of it that git
 * could misuse is refused before git sees it.
 *
 *   {"submodule.update": {REPO, NETWORK, "paths": ["libs/a"], "initialize": true, "recursive": true,
 *                         "restoring": false}}
 *       final: {"skipped":[{"path":"libs/a","mode":"rebase"}]}
 *       Checks out the commits that the index has, and first clones or fetches what is missing. "paths" []: all; one
 *       in conflict is left out. "initialize": puts those that are not in the config there; false: leaves them alone.
 *       "recursive": also the submodules in them. "skipped" are those with another update mode than a checkout:
 *       "rebase", "merge", "none" or "!" and a command. They stay as they are. "restoring" is for a discard: the mode
 *       does not count, and one that is not in the config and on another commit is a failure.
 *       A failure does not stop the others: "submodules_failed" says all of them at the end. With "links" "refuse" a
 *       link does stop it: "path_inside_link". After that and after a cancel the ones before stay updated.
 *       A checkout loses no change: git refuses. Where there is none yet git would force it, so a folder with anything in
 *       it but a .DS_Store is a failure then. A commit that is only in a submodule and on no branch there stays only in
 *       its reflog.
 *       One that is on another commit after git ended with 0 is a failure, as with "submodule.<name>.active" "false".
 *       So is one whose git folder the config places: "submodule.<name>.gitdir" or "extensions.submodulePathConfig".
 *       One that is not checked out is a failure too when the git folder of its name is that of another checkout of the
 *       index: names can change between branches.
 *   {"submodule.auto_update": {REPO, NETWORK, "before": {"libs/a": "<hash>"}}}
 *       final: {"updated":["libs/a"],"skipped":[SKIPPED],"failed":[{"path":"libs/b","message":"..."}]}
 *       SKIPPED = {"path":"libs/c","reason":REASON}
 *       REASON = "not_recorded_before" | "update_mode", with one more field "mode" as above | "moved" (it was not on
 *                the commit in "before") | "on_branch", with "branch" | "dirty" (changes or untracked files)
 *       For after an op that moved the commits in the index. "before" has the ones from before, as
 *       "submodules.recorded" reads them. Updates each submodule that is now another one and that nobody has touched,
 *       and those in it. One that is not in the config or not checked out is not named, nor is one whose .git is a
 *       folder without a repository; another one that git cannot open is in "failed". Only a cancel, or a request that
 *       is wrong, is an error: another one that stops it is in "failed", with the path "" when it is about "cwd" itself.
 *   {"submodule.add": {REPO, NETWORK, "url": "https://example.com/a.git", "path": "libs/a", "branch": "main" | null,
 *                      "recursive": true}}
 *       Clones it, and stages it and .gitmodules. "branch": the one to follow; null: that of the remote. The submodule
 *       is on no branch, as after an update. With "recursive" those in it are cloned too. The clone gets no token of
 *       "credentials", because the same git runs the filters of this repository: only the helpers of the user can sign
 *       in. When a git after it fails the submodule stays added. "unsupported" when the config places its git folder, as
 *       above.
 *   {"submodule.sync": {REPO, "paths": []}}
 *       Copies the URLs of .gitmodules to the config and to the remotes of the submodules, and in those in them. []: all.
 *       Does nothing without a .gitmodules in the worktree. It goes level by level, and looks at the folders and the URLs
 *       of one before git changes it: the first error stops it, and the levels above are done by then.
 *   {"submodule.set_url": {REPO, "path": "libs/a", "url": "../a.git"}}
 *   {"submodule.set_branch": {REPO, "path": "libs/a", "branch": "main" | null}}      null: that of the remote
 *       Both change .gitmodules and do not stage it; the first one also does what a sync does for it, but not for those
 *       in it.
 *   {"submodule.remove": {REPO, "path": "libs/a", "force": false}}
 *       Removes it from the worktree, the index and .gitmodules, stages that, and deletes its folder in "modules" of
 *       git's folder, with all commits that are only there. "force" also deletes changes and untracked files: only when
 *       the user said so. Without it git refuses those. What git refuses, as also changes of .gitmodules that are not
 *       staged, it refuses before the submodule has changed; only "core.worktree" can be corrected by then, see below.
 *       When it fails later, as when another git holds the index, the submodule can be left not checked out. After a
 *       cancel it is the same; once it is gone from the index a cancel stops nothing. After "disk" and
 *       "path_inside_link" the folder in "modules", or a part of it, can be there still.
 *       That folder stays, and it is no error, when somebody else can use it: the .git of the submodule does not lead
 *       there; that of another path of the index or of .gitmodules, of the folder in its "core.worktree" or of any other
 *       folder in the worktree does, such as one that git left behind when the submodule moved, or it leads nowhere
 *       and has "modules/<name>" in it, on Windows also any other that leads nowhere or to a server; the disk takes the
 *       name of another submodule for it; it has a linked worktree that is still there or locked. Not looked at: folders
 *       in another repository or submodule, and those outside of the worktree.
 *       "invalid_submodule" with "name" when that folder could be the one of another submodule, or have it in it, also
 *       when the disk finds it by another name than the one it has. "unsupported" when the config places the git folder.
 *
 *   A path must be that of a submodule in the index, also one in conflict: "not_a_submodule" for a folder with some in
 *   it, or for what only .gitmodules has. "submodule.update" has a failure for it, also for one in conflict. A name with
 *   two paths in .gitmodules is that of no submodule, but the URL and the branch can be set at the path that git takes.
 *   A submodule that is checked out must have a repository of its own, or "not_own_repository" comes before git changes
 *   anything there: git takes the one around it for it. With "initialize" an update has put it in the config by then.
 *   Only "submodule.set_branch" and "submodule.remove" do not ask, because git changes nothing in that one for them. A
 *   .git that is a folder without a repository does not stop a sync.
 *   A submodule can have another path on another branch, and its git folder names only one of them ("core.worktree"). For
 *   the one at the other path all of these but "submodule.set_branch" correct that first, as an update of git does, when
 *   its .git leads to its own git folder and that of no other path of the index does. The gate takes it only after that.
 *
 *   For all of them: "path_inside_link" for a submodule behind a link, or with one in it, as "links" says, but for
 *   "submodule.set_branch", which does not go there. Also when .gitmodules is a link: only "submodule.update",
 *   "submodule.auto_update" and "submodule.sync" take that for none. The time of NETWORK is for each submodule. No
 *   clone and no fetch here may use a protocol that git allows only to a user, whatever "protocol_from_user" says: so
 *   none from a folder, unless the config of the user allows that.
 *
 * For hc_call, without git:
 *
 *   {"ops.write_conflict": {"cwd": "/repo", "path": "src/a.c", "rules": the "rules" of REPO}}      bytes: the file
 *       reply: {}. As "ops.resolve", but the file stays in conflict. Writes to the disk, so keep it away from the main
 *       thread. Take the turn in the lane for it.
 *   {"ops.ignore_pattern": {"file": "src/a.c"} | {"folder": "build"} | {"extension": "log"}}
 *       reply: {"pattern":"/src/a.c"}, for "ops.ignore": ignores this path from the top of the worktree, the folder
 *       without a "/" at its end, or all files with this extension, and nothing else
 *   {"ops.check_path": {"kind": "worktree", "path": "/work/a", "rules": RULES}}      RULES as in THE GIT ENVIRONMENT
 *       reply: {"valid":true}, whether a new worktree may have this path by its text: absolute, no root, no separator
 *       at its end, no empty name, "." or "..", and no control or format character; on Windows with a drive, and only
 *       names that Windows keeps as they are. Looks at no disk.
 *       With the "kind" "submodule" whether a submodule may be at this path, such as "libs/a", from the top of the
 *       worktree: with no "-" in front, no ".git" in it, and no "\\" on Windows.
 *   {"ops.check_url": {"kind": "submodule" | "remote", "url": "../a.git", "rules": RULES}}
 *       reply: {"valid":true}. For "submodule": "https://", "ssh://", "[user@]host:path", "./" or "../", and nothing
 *       that git or ssh would run or take for an option. For "remote" as in "remote.add"; the rules mean nothing then.
 *   {"demo.remove": {"folder": "/data/demos/demo-0a1b2c3d", "parent": "/data/demos", "homes": ["/Users/me"]}}
 *       reply: {}. Removes the demo with all that is in it, for good. A link in it goes, and what it leads to stays.
 *       "parent" is where the host keeps its demos, and "homes" are the folders of the user, at least one. All are
 *       absolute. "demo_refused" when anything speaks against it, and nothing was removed. After a "disk" a part can be
 *       gone, and the same request, or "demo.sweep", takes the rest. But an empty folder can stay for good, when only
 *       that one could not be deleted.
 *       This and "demo.sweep" wait for the disk and try again for a while when a file is in use, so keep them away from
 *       the main thread.
 *   {"demo.sweep": {"parent": "/data/demos", "homes": ["/Users/me"]}}
 *       reply: {"left":[{"path":"/data/demos/demo-1","error":{"kind":"disk","fields":{...}}}]}
 *       Removes every demo in "parent", also those that are in use: for a start of the app, before it makes one. "left"
 *       are the folders and files with the name of a demo that stay, each with a whole error of the table below. No
 *       "parent" is no error. "demo_refused" with the path of "parent" when it is behind a link.
 *
 * The errors of all ops with a REPO, beside those of a git and "listing_malformed":
 *   "invalid_name" {what, value}    "what" is "branch", "tag", "remote", "object_id", "remote_url", "refspec",
 *                                "mainline" or "worktree_path", which is also one where something is, or without a
 *                                folder for it
 *   "no_paths"                   an empty list, which git would take for everything
 *   "unsupported" {value}        what the op does not do
 *   "rebase_would_conflict" {paths, local_changes}    the branch and the changes are as they were. "local_changes":
 *                                they did not fit, else a commit did not. The paths can be [], as when a staged change did
 *                                not fit
 *   "head_moved" {expected}      nothing has changed
 *   "stash_not_found" {hash}     no stash has this commit any more
 *   "invalid_todo" {reason, value}    the rows cannot be read, or not be run, and nothing has changed. "value" is what
 *                                the reason is about, null when it says all: "invalid_object_id", "not_a_commit",
 *                                "not_ancestor_of_head", "merge_commit" (git would flatten it),
 *                                "non_contiguous_selection" (null), "selection_too_small" (null),
 *                                "nothing_to_fold_into", "empty_message", "commits_changed" (null; the rows are not the
 *                                commits of now), "unsafe_path", "nothing_to_replay" (the name)
 *   "no_operation"               there is nothing to go on with
 *   "not_a_worktree" {path}      git lists none at this path
 *   "main_worktree" {path}       it cannot be removed
 *   "current_worktree" {path}    "cwd" is in it
 *   "worktree_inside" {path}     this worktree, which can be the main one, is in the folder of the one to remove, and
 *                                git would delete it too
 *   "git_dir_on_share" {path}    git's folder is on a server, but the worktree is not
 *   "path_inside_link" {path}    git could leave the worktree through this path
 *   "unreadable_path" {path}     not UTF-8, as git quotes it
 *   "unsafe_path" {path}         leads out of the worktree or into a .git, or is below a link
 *   "autostash_kept" {hash}      the user's changes could not be put back, and are in the stash of this commit; null
 *                                when git did not say which: unless they are in the worktree, it is the newest one
 *   "undo_failed" {reason, path}    see UNDO
 *   "disk" {path, error}         the core could not write or delete this file, and why
 *   "token_withheld" {reason, error}    git could not sign in, and this is why it had no token. "error" is a whole
 *                                error of this table, that of git. Each "reason" has one more field:
 *                                "repo_network_config" and "submodule_recursion" {keys}, "remote_group" {name}, all as
 *                                "git_env.network_token" says them, and "no_account" {host}: no CREDENTIAL is for
 *                                this host
 *   "remotes_failed" {failures, tags}    [{"remote":"origin","error":{"kind":"timeout","fields":{}}}], each with a
 *                                whole error of this table. All others were fetched. "tags" is TAGS, {} but for
 *                                "fetch.background"
 *   "pull_would_conflict" {branch, paths}    the branch is as it was. The paths are from the top of the worktree, and
 *                                [] for a rebase, as git does not say them
 *   "pull_needs_checkout" {branch, reason}    the same, and "reason" says in English what git cannot do
 *   "pull_request_changed", "no_common_history"    see "fetch.pull_request"
 *   "folder_exists" {path}       see "clone.run"
 *   "clone_left" {path, reason, error}    a clone failed, and what it made is still at "path". "error" is a whole error
 *                                of this table: why it failed. "reason" says why it is there: "by_git" (nobody asked
 *                                to remove it), "not_a_folder", "holds_link" with one more field {link}, "replaced"
 *                                (it can be another folder by now), "not_a_clone" (it has files, but no .git), "disk" with
 *                                one more field {text}: the system did not let it go, and a part can be gone
 *   "init_refused" {reason, path}    see "init.run". "path" is the "folder" as given, and "reason" is
 *                                "network_or_device_path", "not_a_full_path", "root", "home", "protected_folder" or
 *                                "no_parent"
 *   "demo_refused" {reason, path}    see "demo.remove". "path" as given, and "reason" is "not_a_demo" (no real folder,
 *                                or without the file .histq-demo that tells one), "wrong_parent" (not directly in
 *                                "parent"), "protected_folder" (a root, a home, or a folder that holds one) or
 *                                "link_on_path" (a folder on the way is a link or cannot be read)
 *   "submodules_failed" {failures, skipped}    [{"path":"libs/a","message":"..."}]: each with what git said, or a
 *                                sentence in English, for the user. "skipped" as in the reply of "submodule.update". All
 *                                others were updated
 *   "invalid_submodule" {what, value}    "what" is "url" (the value is without a password), "path", "name" (its folder
 *                                in "modules" would be outside of it, behind a link, or in the one of another submodule),
 *                                "not_a_submodule" (.gitmodules has none at this path, or more than one, or
 *                                another path for the same name) or
 *                                "not_own_repository" (in its folder is no repository, or the one around it)
 *   "remote_group_loop" {name}   a fetch of this group of remotes would never end
 *   "ask_pass_missing"           see NETWORK
 * A journal or a "folder" that is not absolute is an "invalid_message" with the field "journal" or "folder", but for
 * that of "init.run" with "protected". So are a "hooks_folder", a "root_folder" and a "parent". Of a demo also "homes"
 * without a folder or with one that is not absolute, and "dates" with one in another form.
 */

/*
 * UNDO. The history of a repository is a file that the core writes. HISTORY is its content, JSON in the byte section,
 * as the apps have always written it: {"version":1,"undo":[...],"redo":[...]}, the next one of each list last, and
 * "pending" and "resolves" when there are any. A missing file, or none, is an empty history.
 *
 *   {"undo.read": {"journal": "/data/undo/a.json", "limits": LIMITS}}    for hc_call
 *       bytes of the reply: HISTORY, as the file has it but for older entries (LIMITS). Starts no git.
 *   {"undo.load": {REPO, "skip_stale": true}}    for hc_start, only reads
 *       bytes of the final: HISTORY. With "skip_stale" without what "undo.step" would skip: the last entries that
 *       staged or unstaged something when the index is another one by now, and resolved files of another operation. So
 *       the last ones left are what comes next. Else as "undo.read".
 *   {"undo.step": {REPO, "direction": "undo" | "redo"}}    for hc_start, in the lane
 *       final: {"id":"6F9619FF-8B86-D011-B42D-00C04FC964FF","kind":"commit","title":"Commit \"Fix\"",
 *               "date":"2026-12-29T10:11:12Z"}, the entry that was undone or redone; "kind" as in HISTORY
 *       While git is in the middle of something, only the files resolved in it are undone and redone. When it fails the
 *       entry stays where it was, and the same step again finishes what stopped halfway.
 *
 *   The "reason" of an "undo_failed"; "path" is null but for two:
 *       "nothing_to_undo", "nothing_to_redo"
 *       "repository_changed"       something else has changed what the step would change
 *       "operation_in_progress"    end or abort that first
 *       "objects_missing"          git has deleted what the step needs
 *       "unsafe_path" {path}       the step would write below a link, or outside of the worktree
 *       "unreadable_journal"       no history of version 1, too big, or with something that no app writes
 *       "symlink_not_allowed" {path}    Windows does not let this user make the link
 *       "conflict_gone"            git does not know the conflict of a resolved file any more
 */

/*
 * HOST KEYS, for "Trust Host". The host reads and writes known_hosts itself.
 *
 *   HOST = {"name":"example.com","port":2222}    "port" is null, or left out in a request, for the default. It may come
 *                                                from a URL: untrusted until "hostkey.check".
 *   SCAN = {"program": "/usr/bin/ssh-keyscan", "cwd": "/", "env": {...}, "stop_mode": "kill_tree", "host": HOST}
 *          The first four as in GIT. The core adds the arguments and a limit of 20 s and 1 MB.
 *   HOST_KEY = {"line":"[example.com]:2222 ssh-ed25519 AAAA...","type":"ssh-ed25519","fingerprint":"SHA256:..."}
 *
 *   {"hostkey.from_error": {"stderr_tail": "..."}}
 *       reply: {"host":HOST,"key_changed":false}
 *       The host that ssh names, or null: then ask "hostkey.from_url". "key_changed" says that known_hosts has another
 *       key, which can be an attack: warn, never offer to trust it.
 *   {"hostkey.from_url": {"url": "git@example.com:a/b.git", "drives": false}}
 *       reply: {"host":HOST}, or {"host":null} for a remote without ssh
 *       With "drives", as on Windows, C: starts a path; else it is the host "c".
 *   {"hostkey.check": HOST}
 *       reply: {"known_hosts_name":"[example.com]:2222"}, how known_hosts names it
 *   {"hostkey.scan": SCAN}              for hc_start
 *       final: {"keys":[HOST_KEY]}, at least one. Checks the host first. Show the fingerprints for the user to compare.
 *   {"hostkey.addition": {"host": HOST, "lines": ["..."]}}
 *       bytes: the present content of known_hosts, empty without a file. "lines" are those the user trusts.
 *       reply: no JSON; the bytes to append to the file. Checks the host and every line again.
 *
 * The errors, none with fields: "invalid_host", "invalid_port", "no_keys", and "key_changed" when known_hosts has
 * another key of the same type for the host. A line that is no key of the host is an "invalid_message" with the field
 * "lines".
 */

/*
 * NEW SSH KEYS.
 *
 *   KEYGEN = {"program": "/usr/bin/ssh-keygen",    an absolute path; null, or left out, when the host has none
 *             "env": {...}, "stop_mode": "kill_tree",        as in GIT
 *             "path": "/Users/me/.ssh/id_work",    of the private key, absolute. The public one is next to it, with
 *                                                  ".pub" at the end.
 *             "path_rules": "posix" | "macos" | "windows",   with "windows" no path on a share or a device
 *             "comment": "me@example.com",         can be empty
 *             "refuse_link_folder": true}          the folder of the key must not be a link
 *
 *   {"ssh_key.generate": KEYGEN}        for hc_start
 *       Makes an ed25519 key without a passphrase, and its folder, for the user alone, when there is none. Takes at
 *       most 30 s. Nothing that is there is replaced or written through.
 *       final: {"exit_code":0,"stderr_tail":""}. There is a key only with 0; it may also be 1 and 255. The host then
 *       makes the private key readable for the user alone, where ssh-keygen does not, before it reads the public one.
 *
 *   The errors, in the order of the checks, beside those of a program that runs:
 *     "invalid_comment"          starts with "-" or has a control character
 *     "invalid_path"             also when the name starts with "-" or is empty, or something has a control character
 *     "key_exists" {path}        of the private or the public key: something is there, be it a link to nothing
 *     "program_missing"
 *     "link_folder"
 *     "disk_failed" {message}    the system does not say what is there, or cannot make the folder
 */

/*
 * FINDING GIT, and on Windows OpenSSH.
 *
 *   FIND = {"search": {"folders": ["/opt/homebrew/bin", "/usr/bin"]} | {"paths": ["/opt/git/bin/git"]},
 *           "on_unusable": "stop" | "next", "stop_mode": "interrupt" | "kill_tree"}
 *          "folders": looks for git (git.exe on Windows) in each, in order. A folder counts once, and is left out when
 *                     it is not absolute, or on Windows a UNC or device path; nothing touches the disk for those.
 *                     Folders without an executable git are passed over.
 *          "paths":   gits that the host has chosen, such as the one from the settings, with any ~ expanded. One that
 *                     is not absolute (as above) or not executable is a "git_not_executable".
 *          "on_unusable": what follows a git that cannot be used: "stop" ends with its error; "next" goes on, and when
 *                     no git can be used the first error comes. Missing Command Line Tools never end the search.
 *          "stop_mode": as in GIT.
 *
 *   {"git.find": FIND}                  for hc_start
 *       final: {"path":"/usr/bin/git","version":[2,39,5]}, a git that ran and is 2.36 or later. Each one tried takes a
 *       "git --version" with a small environment of the core's own and a limit of 5 s. On macOS /usr/bin/git, also
 *       behind a link, takes an "xcode-select -p" first; then "path" is the git in the folder that names.
 *   {"git.version": {"output": "git version 2.39.5 (Apple Git-154)"}}
 *       reply: {"version":[2,39,5]}, or {"version":null}
 *   {"git.windows_folders": {"path": "...", "program_files": "...", "program_files_x86": "...",
 *                            "local_app_data": "...", "user_profile": "..."}}
 *       The values of PATH, ProgramFiles, ProgramFiles(x86), LOCALAPPDATA and USERPROFILE, each null or left out when
 *       unset. Works on any system.
 *       reply: {"folders":["C:\Program Files\Git\cmd"]}, where to look for git, for "git.find" to filter
 *   {"ssh.windows_folders": {"system_root": "C:\Windows", "git": "C:\Program Files\Git\cmd\git.exe"}}
 *       SystemRoot and the git found, either null or left out. Works on any system.
 *       reply: as above, where to look for ssh and its tools
 *
 * The errors of "git.find": "cancelled",
 *   "git_not_found", without fields,
 *   "git_tools_missing", without fields: the only git is /usr/bin/git, and the Command Line Tools are not installed,
 *   "git_not_executable" {path}: also for a program that could not be started,
 *   "git_too_old" {version}, as [2,35,1],
 *   "git_unrecognized" {output}: "git --version" failed, took too long or printed no version. The output is that of an
 *       unknown program, untrimmed and up to 64 KB: clean and cut it before it is shown.
 */

/*
 * THE LOGIN SHELL, whose PATH has the user's own tools. Not on Windows, where these are unknown requests.
 *
 *   {"login_shell.path": {"env": {"SHELL": "/bin/zsh", "HOME": "/Users/me"}}}    for hc_start
 *       "env" is the complete environment of the app. Runs SHELL, or without one the shell of the account.
 *       final: {"path":"/usr/bin:/bin"}, as the shell printed it, so check or merge it; {"path":null} when the shell
 *       failed or gave none within 8 s. Nothing says why, and nothing else of the environment comes out.
 *       The answer does not wait until the shell ends. It then gets SIGTERM, and the core reaps it in the background.
 *   {"login_shell.is_valid": {"path": "/usr/bin:/bin"}}
 *       reply: {"valid":true} for a list of absolute folders without an empty entry, a line break or a NUL
 *   {"login_shell.merged": {"path": ".:/usr/bin"}}
 *       reply: {"path":"/usr/bin:/opt/homebrew/bin:/usr/local/bin"}, with Homebrew's folders, each folder once, without
 *       empty and relative ones
 */

/*
 * HOSTING: GitHub, GitLab and the like. The core opens no connection. It asks the host for one request at a time and for
 * the account's token (hc_host_callback), and decides itself where a token may go, which redirect is followed, and what an
 * error shows. A token, a password, a code and everything that holds one is a byte field in every message, and in no error.
 *
 *   {"hosting.call": {"client": 7, "options": {}, "method": {"current_user": {}}}}
 *       Asks the code host of a client ("hosting.open") for something. "client" is its handle. Keep it until the final
 *       event. "method", so far only for GitHub:
 *         {"current_user":{}}   The user of the token
 *       final: {"value":USER}
 *       USER = {"id":1,"login":"octo","avatar_url":null,"html_url":null,"name":null,"extra":{"reviewer_id":null}}, the
 *       names of GitHub; "extra" has what other code hosts tell
 *   {"hosting.device.start": {"flow": FLOW, "scopes": ["repo"]}}
 *       Asks the code host for a code that the user types there.
 *       final: {"device_code":[0,40],"user_code":"ABCD-1234","verification_uri":"https://github.com/login/device",
 *               "verification_uri_complete":null,"expires_in":900,"interval":5}, the last two in seconds
 *   {"hosting.device.wait": {"flow": FLOW, "device_code": [0,40], "expires_in": 900, "interval": 5}}
 *       Waits and polls until the user has approved. 1 to 60 seconds between two polls, for at most 30 minutes.
 *       final: TOKENS
 *   {"hosting.device.refresh": {"flow": FLOW, "refresh_token": [0,40]}}
 *       final: TOKENS. Once the code host has answered, the old refresh token may be worthless: take the result also
 *       after a cancel.
 *   {"hosting.oauth.exchange": {"client": OAUTH, "code": [0,40], "verifier": [40,43]}}
 *       Tokens for the code of a callback. "verifier" is that of "hosting.oauth.start", or null.
 *       final: TOKENS. The code works once: take the result also after a cancel.
 *   {"hosting.oauth.refresh": {"client": OAUTH, "refresh_token": [0,40]}}
 *       final: TOKENS, as for "hosting.device.refresh"
 *   {"hosting.refresher.token": {"handle": 7, "key": "gitlab.1.gitlab.com", "rejected": [0,40]}}
 *       The access token of an account, renewed when it is about to expire. "key" names the account in the store of the
 *       host. "rejected" is the token that the code host has just refused, or null. All ops for a key wait for the same
 *       renewal, which is a load ("start_load"): a cancel ends only the op, and the renewal goes on and saves its tokens.
 *       final: {"access_token":[0,40]}
 *   {"hosting.load": {"handle": 7, "load": 5}}
 *       Runs a load that several ops wait for, as the host request "start_load" asks. Never cancel it, and keep the
 *       handle and what answers its requests until the final event: others wait for it.
 *       final: {}. What the load brought, or its error, goes to those who wait.
 *
 *   FLOW = {"kind": "github" | "gitlab", "host": "github.com", "base_path": ["gitlab"], "client_id": "..."}
 *       "base_path": the segments of GitLab's relative URL root, else [].
 *   OAUTH = {"authorize_url": "https://host/authorize", "token_url": "https://host/token", "id": "...",
 *            "secret": [0,40], "redirect_uri": "http://127.0.0.1:47823/callback", "scope": "a b", "pkce": false}
 *       "secret" is null for a client without one. "redirect_uri": that form, or "http://localhost:<port>".
 *   TOKENS = {"access_token":[0,40],"refresh_token":[40,40],"expires_in":7200}, the last two null when the code host
 *       sends none
 *
 * Calls, for hc_call:
 *   {"hosting.open": {"kind": "github", "host": "github.com", "base_path": []}}
 *       A client, without a request. "kind": "github", "gitlab", "bitbucketCloud", "bitbucketDataCenter" or
 *       "azureDevOps". "base_path": the segments of GitLab's relative URL root, or of Bitbucket's context path, else [].
 *       reply: {"handle":8,"facts":{"capabilities":1023,"merge_methods":["merge","squash","rebase"],
 *               "merge_options":["deleteSourceBranch"],"reaction_kinds":["+1"],"hide_reasons":["SPAM"]}}.
 *       "capabilities" has the bits of HostingCapabilities, which both apps number alike.
 *   {"hosting.web_url": {"client": 8, "repository": {"host": "github.com", "path": ["octo", "hello"]},
 *                        "target": "repository" | {"branch": "main"} | {"commit": "0123abcd"} | {"pull_request": 1} |
 *                                  {"issue": 1}}}
 *       reply: {"url":"https://github.com/octo/hello"}, the page for a browser, or {"url":null} when there is none
 *   {"hosting.checkout": {"client": 8, "number": 1, "label": "octo:fix", "branch": "fix"}}
 *       reply: {"ref":"pull/1/head"}, the ref below "refs/" that has the head of a pull request, or {"ref":null} when it
 *       cannot be fetched. "label" and "branch" are those of its head; "label" is null for a fork.
 *   {"hosting.remote_url": {"url": "git@github.com:octo/hello.git", "drives": false}}
 *       reply: {"remote":{"host":"github.com","segments":["octo","hello"],"has_username":true,"has_password":false}}, or
 *       {"remote":null} for a local path, another scheme, and a URL whose host or names are not plain. With "drives", "C:"
 *       starts a path.
 *   {"hosting.oauth.check": {"client": OAUTH}}
 *       reply: {"callback_path":"/callback"}, the path of "redirect_uri", or the error that every other request with this
 *       client ends with
 *   {"hosting.oauth.start": {"client": OAUTH, "random": [0,64]}}
 *       A new sign-in. "random" are 64 new bytes of the secure generator of the system; 32 do without "pkce".
 *       reply: {"url":[0,300],"state":[300,43],"verifier":[343,43]}. Open "url" in the browser, and keep the other two for
 *       this sign-in. "verifier" is null without "pkce".
 *   {"hosting.oauth.code": {"client": OAUTH, "target": [0,90], "state": [90,43]}}
 *       reply: {"code":[0,40]}, from what the browser asked for ("/callback?code=...&state=..."). Anyone can send such a
 *       request: one that is not the answer to this sign-in is an error, and the real one can still come.
 *   {"hosting.refresher.new": {}}
 *       reply: {"handle":7}. One for all accounts of a store.
 *   {"hosting.refresher.forget": {"handle": 7, "key": "gitlab.1.gitlab.com"}}
 *       After a disconnect, and before and after the save of a new sign-in. A renewal that runs saves no tokens any more,
 *       and the ops that wait for it end with "cancelled". One whose "store_write" has been asked for is not taken back.
 *       reply: {}
 *   {"hosting.cache.forget": {"account": {"profile": "1", "kind": "github", "host": "github.com", "base_path": null,
 *                             "login": "octo"}, "repository": {"host": "github.com", "path": ["octo", "hello"]},
 *                             "lists": ["labels"]}}
 *       After a write to these lists of a repository, which the core keeps in memory for five minutes.
 *       reply: {}
 *
 * "hosting.call" and the device and OAuth ops have the item
 * {"loaded":{"load":5,"method":"GET","url":"https://...","status":200}}, once for each request with its redirects, as it
 * ends or, for "hosting.call", before the final event. "load" is that of its "http"; "url" the first one; "status" 0
 * without an answer. The refresher sends no requests of its own, so it has no items.
 *
 * Their errors: "cancelled",
 *   "hosting_failed" {kind, text, status, resets_at, retry_after_seconds}: "kind" is "invalid_host", "invalid_token",
 *       "wrong_host", "unauthorized", "forbidden", "not_found", "rate_limited", "secondary_rate_limited",
 *       "validation_failed", "head_changed", "graphql", "http", "invalid_response" or "transport"; the rest is left out
 *       when the kind has none. "resets_at" in milliseconds since 1970. "text" can be the code host's: masked and cut,
 *       show it, never trust it,
 *   "host_error" {id, class, kind, status, text}: the host's own error comes back, to be found by its id. 0 is none of
 *       the host's: show the text,
 *   "device_flow_failed" {reason, code, description}: "reason" is "expired", "access_denied" or "failed", which has the
 *       OAuth error as "code", and "description" when the code host sent one, else null,
 *   "code_flow_failed" {reason, code, description}: the same for the "hosting.oauth" messages. "reason" is
 *       "missing_client" (an empty id or secret), "invalid_callback", "access_denied" or "failed",
 *   "renewal_failed" {reason}, of "hosting.refresher.token": "reason" is "reconnect_needed", when only a new sign-in
 *       helps, or "store_failed", when the store could not be read, or not take the new tokens. An answer to "renew" that
 *       says neither comes back as what it is, mostly "host_error".
 */

/* Frees what hc_call wrote to `reply` and empties it, so a second call does nothing. Null does nothing. */
void hc_free(hc_message *HC_NULLABLE reply);

/* Gets the events of one op, one after another, on threads of the core. `context` is the one given to hc_start. Return
 * soon: once about 1 MB of output waits for the callback, git waits too, and a timeout is not noticed. */
typedef void (*hc_event_callback)(void *HC_NULLABLE context, uint64_t op, int32_t kind, const hc_message *message);

/* Starts an op and returns its id, which is never 0 and never used again.
 *
 * The first events, even the final one, can arrive BEFORE this function returns, so the callback must find its state
 * through `context`, not through the id.
 *
 * With an id, exactly one final event comes: also for a request that cannot be read, after a cancel and after a panic.
 * Nothing uses `context` after the final event returned; free it there.
 *
 * 0 means that the op did not start: `callback` is null or the system has no thread left. Then no event comes, and the
 * host frees `context` itself. */
uint64_t hc_start(const hc_message *request, hc_event_callback HC_NULLABLE callback HC_SENDABLE,
                  void *HC_NULLABLE context);

/* Asks an op to end, and does not wait until it has. The final event still comes, once git is gone: "cancelled", or the
 * result when the op had just finished. An op that changes the repository can first run more gits, to record what it did
 * and to put changes back; no cancel stops those. Any number of calls is fine, also for a finished or unknown op. It
 * returns at once, so it may be called on the UI thread: the processes are ended on another thread. */
void hc_cancel(uint64_t op);

/* Asks the host for something on behalf of an op. Runs on a thread of that op, which waits for the answer; so it never
 * runs after the op's final event. `context` is the one given to hc_set_host, `op_context` the one given to hc_start
 * (the id may not be known to the host yet, as with events). The message:
 *
 *   {"process_started":{"pid":123}}    The pid stays git's until the answer, also when git has already exited. An
 *                                      exited git counts as started: answer with success. A failure kills git and
 *                                      its children, and the op fails with "host_failed".
 *   {"log_layout":{}}                  What the graph shows besides the commits. Answer with a LAYOUT. After a failure
 *                                      the op stops its git and fails with that error.
 *
 * and for the ops of HOSTING:
 *
 *   {"http":{"load":5,"method":"POST","url":"https://host/x","origin":"https://host","headers":[["Accept","text/plain"]],
 *            "authorization":[0,47],"body":[47,20]}}
 *       Send this one request, fresh and not from a cache, and follow no redirect. "authorization" is the value of that
 *       header and "body" the body, each null without one. Parse "url", and send nothing unless it is https and has the
 *       scheme, host and port of "origin". "load" is the same for a request and its redirects.
 *       Answer: {"status":302,"headers":[["Link","..."]],"redirect":"https://host/y"}, and the body as the byte section.
 *       "redirect": where a redirect leads, joined to "url"; left out without one.
 *   {"token":{"rejected":[0,40]}}      The account's token. "rejected" is the one that the code host has just refused, or
 *                                      null. Answer: {"token":[0,40]}, or {"token":null} for an account without one.
 *   {"wait":{"milliseconds":5000}}     Answer with {} once the time is over.
 *   {"start_load":{"load":5}}          Start the op "hosting.load" with the "handle" of this op and answer at once
 *                                      with {}. Start it in this callback: no cancel of this op may stop it.
 *   {"now":{}}                         Answer: {"now":2000000000000}, in milliseconds since 1970.
 *   {"store_read":{"key":"..."}}       The tokens of the account, not from a cache: another process may have renewed them.
 *                                      Answer: {"pair":PAIR}, or {"pair":null} for an account without them.
 *   {"store_write":{"key":"...","pair":PAIR}}
 *       Save them, and answer with {} once that is done.
 *       PAIR = {"access_token":[0,40],"refresh_token":[40,40],"expires_at":2000000000000}, the last two can be null
 *   {"renew":{"key":"...","refresh_token":[0,40]}}
 *       Ask the code host of the account for new tokens, with "hosting.device.refresh" or "hosting.oauth.refresh".
 *       Answer: TOKENS. Fail it with the "kind" and "status" of that error: "unauthorized", and "http" with 400, mean that
 *       the code host refused the refresh token.
 *
 * Fail those with {"kind":"host_error","fields":{"id":1,"class":"hosting","kind":"transport","status":null,"text":"..."}}.
 * The host keeps its own error under "id", which is not 0. "class" is "hosting" for an error with a "kind" of
 * "hosting_failed" and the status of the code host, if any, "cancelled", or "other". "text" must quote no secret, though
 * the core masks those it knows.
 * A request that the host does not know: fail it with the kind "no_host". An empty answer could be taken for one.
 *
 * An op can ask several at the same time, each on a thread of its own: a log read both, and "refs.read" up to three
 * "process_started", one for each git.
 *
 * Answer every request with hc_host_reply, from this callback or later from any thread, also one that comes after
 * hc_cancel: it can be for a git that no cancel stops, or for "start_load", and then the op waits for the answer. For
 * any other request a cancelled op no longer waits, nor does one that reads several things at a time for the rest of
 * them once one has failed. Its final event then says that the host can drop what it still does for the op. Nothing else
 * ends the wait: "timeout_ms" cannot fire during "process_started", though the time counts, so a late answer can end in
 * "timeout"; and when a git fails during "log_layout" or the "process_started" of another one, the op's error comes only
 * after the answer. */
typedef void (*hc_host_callback)(void *HC_NULLABLE context, uint64_t request, uint64_t op,
                                 void *HC_NULLABLE op_context, const hc_message *message);

/* Sets the host's callback, once per process and before the first op that needs it; a second call gives
 * HC_BAD_ARGUMENT. `context` must stay valid until the process ends. */
int32_t hc_set_host(hc_host_callback HC_NULLABLE callback HC_SENDABLE, void *HC_NULLABLE context);

/* Answers a request. `status` is HC_OK, or anything else for a failure, whose message is an error as above. Null is an
 * empty message. An answer to an unknown, answered or cancelled request does nothing. */
void hc_host_reply(uint64_t request, int32_t status, const hc_message *HC_NULLABLE message);

/* Gives a handle back, and returns at once: a log version is freed on another thread; a ticket leaves its lane at once.
 * The host owns every handle an event or a reply brings, also when the op is cancelled or fails later. Releasing twice
 * does nothing; a handle's number is never used again. */
void hc_release(uint64_t handle);

/*
 * A window of graph rows, as hc_log_rows writes it. Every row is a commit; "log.synthetic" has the others.
 *
 *   hc_log_window                       at 0
 *   hc_log_row[window.count]            at 24
 *   hc_log_segment[window.segment_count]    behind the rows
 *   texts and parent hashes             behind the segments, unaligned
 *
 * Every hc_range.start is a byte offset from the start of the buffer. All texts are UTF-8 from the repository: show
 * them, never trust them.
 */
typedef struct hc_log_window {
    uint64_t total;         /*  0  The rows of this version. */
    uint32_t count;         /*  8  The rows in this window. */
    uint32_t segment_count; /* 12 */
    uint32_t lanes;         /* 16  The most lanes a row of this version draws in, one that is no commit included. */
    uint32_t complete;      /* 20  0 for a first page, else 1. */
} hc_log_window;            /* 24 bytes */

typedef struct hc_range {
    uint32_t start; /*  0 */
    uint32_t count; /*  4  Bytes for a text, segments for `top` and `bottom`, hashes for `parents`. */
} hc_range;         /*  8 bytes */

typedef struct hc_log_row {
    int64_t author_time;    /*   0  Unix seconds. */
    int64_t committer_time; /*   8 */
    uint8_t hash[32];       /*  16  Raw bytes; zero behind hash_len. */
    hc_range parents;       /*  48  Raw hashes of hash_len bytes each, the first parent first. */
    hc_range author_name;   /*  56 */
    hc_range author_email;  /*  64 */
    hc_range subject;       /*  72 */
    hc_range top;           /*  80  The lines from the row's top edge to its center. */
    hc_range bottom;        /*  88  The lines from the center to the bottom edge. */
    uint32_t lane;          /*  96  The node's lane, 0 = leftmost. */
    uint32_t width;         /* 100  The number of lanes this row draws in. */
    uint32_t color;         /* 104  The node's palette index. */
    uint32_t hash_len;      /* 108  20 or 32. */
} hc_log_row;               /* 112 bytes */

#define HC_SEGMENT_STRAIGHT 0 /* Stays in its lane. */
#define HC_SEGMENT_BEND_IN 1  /* Top only: comes down lane `from` and bends into the node. */
#define HC_SEGMENT_BEND_OUT 2 /* Bottom only: leaves the node and bends out to lane `to`. */

typedef struct hc_log_segment {
    uint32_t from;    /*  0  The lane at the upper end. */
    uint32_t to;      /*  4  The lane at the lower end. */
    int32_t owner;    /*  8  The row of the commit the line leaves from, -1 for a row that is no commit. */
    uint8_t color;    /* 12  The palette index. */
    uint8_t shape;    /* 13  HC_SEGMENT_... */
    uint8_t dashed;   /* 14  0 or 1. */
    uint8_t reserved; /* 15  0. */
} hc_log_segment;     /* 16 bytes */

_Static_assert(sizeof(hc_message) == 32, "hc_message");
_Static_assert(sizeof(hc_log_window) == 24, "hc_log_window");
_Static_assert(sizeof(hc_range) == 8, "hc_range");
_Static_assert(sizeof(hc_log_row) == 112, "hc_log_row");
_Static_assert(offsetof(hc_log_row, parents) == 48, "hc_log_row.parents");
_Static_assert(offsetof(hc_log_row, lane) == 96, "hc_log_row.lane");
_Static_assert(sizeof(hc_log_segment) == 16, "hc_log_segment");

/* Copies up to `count` rows from row `first` into the host's `buffer`, which must be 8-byte aligned. A window beyond the
 * end is cut, down to no rows at all: read hc_log_window.count.
 *
 * `needed` always gets the size of the window in bytes, 0 when there is an error. With HC_BUFFER_TOO_SMALL nothing was
 * written: grow the buffer to `needed` and call again. A version never changes, so the second call fits. Keep the
 * buffer for the next draw. 60 rows usually take 10 to 25 KB. `buffer` may be null when `capacity` is 0. */
int32_t hc_log_rows(uint64_t handle, uint64_t first, uint32_t count, void *HC_NULLABLE buffer, size_t capacity,
                    size_t *needed);

#if defined(__clang__)
#pragma clang assume_nonnull end
#endif

#endif
