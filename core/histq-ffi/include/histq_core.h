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
 *   {"log.read": {"git": GIT, "order": "date" | "branch", "coloring": "branch" | "column"}}
 *                           items: {"version":{"handle":7,"total":500,"complete":false}}, the first page while git
 *                                  still runs and then the complete log; under 500 commits only the complete one
 *                           final: {"total_us":1,"first_page_us":1,"index_us":1,"layout_us":1}; first_page_us is null
 *                                  without a first page
 *   {"lane.wait": {"ticket": 9}}    final: {}, see THE WRITE LANE
 *   {"hostkey.scan": SCAN}          final: {"keys":[HOST_KEY]}, see HOST KEYS
 *   {"git.find": FIND}              final: {"path":"/usr/bin/git","version":[2,39,5]}, see FINDING GIT
 *   {"login_shell.path": {"env": {...}}}    final: {"path":"/usr/bin:/bin"}, see THE LOGIN SHELL
 *
 *   GIT = {"program": "/usr/bin/git", "args": ["status"], "cwd": "/repo",
 *          "env": {"PATH": "/usr/bin"},        the complete environment, nothing is inherited
 *          "stop_mode": "interrupt" | "kill_tree",    how a cancel or timeout stops git; no "interrupt" on Windows
 *          "stdin": [0, 5],                    optional
 *          "timeout_ms": 5000,                 optional
 *          "allowed_exit_codes": [0, 1],       optional, [0] when left out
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
 *          read environment (GitInvocation builds it: core.fsmonitor=false, core.hooksPath=/dev/null, no external diff,
 *          no filter or diff driver, no transport): "git.run" and "git.stream" add nothing to it.
 *          For "log.read" the args come before "log", for -c options.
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
 *           Once for every git that ran, right before the final event: also after a failure, a cancel or a timeout, but
 *           not with "launch_failed" or for a cancel before the start. "verb" is the first argument behind git's own
 *           options (for "log.read" always "log") and the only one that is told; "ms" the time from the start to the
 *           end; "folder" the last part of "cwd", "-" for a root; "exit_code" 128 + "signal" when a signal ended git,
 *           else "signal" is null.
 *
 *   {"log.find": {"handle": 7, "hash": "<40 or 64 lowercase hex digits>"}}    only for hc_call
 *                           reply: {"row":12}, or {"row":null} when the version has no such commit
 *   {"git.classify": {"stderr_tail": "...", "stdout_tail": "..."}}            only for hc_call
 *                           reply: {"class":"auth"}, a CLASS, for a git that did not run here
 *
 *   The calls on text (syntax colours, fuzzy ranking) stand further down, at TEXT CALLS, and those on tabs, shortcuts
 *   and tab icons at MODEL CALLS.
 *
 * An unknown key is an error, so a misspelled option cannot go unnoticed.
 *
 * ERRORS. {"kind":"...","fields":{...}}. The kinds: "cancelled", "timeout", "launch_failed" {message},
 * "host_failed" {cause}, "git_failed" {class, exit_code, signal, stderr_tail}, "stdout_too_large" {limit, exit_code},
 * "invalid_message" {line, column} or {field}, "too_large", "no_handle", "no_host", "panic" {at}, those of HOST KEYS
 * and FINDING GIT, and any kind the host itself answers with. The answer to "process_started" is different: "no_host" or
 * the host's own kind is then the cause of a "host_failed".
 *
 *   CLASS = "host_key" | "index_lock" | "non_fast_forward" | "conflict" | "auth" | "other"
 *           What git ran into, read from the last 8 KB of both streams. The end of stdout stays in the core.
 *   "exit_code" is 128 + "signal" when a signal ended git; else "signal" is null, on Windows always.
 *   "stderr_tail", here and in a result, is the last 8 KB of stderr without the user part of every URL. When stderr
 *   filled them, its first line is left out: it can be the rest of such a URL. It is still git's own text, which may
 *   quote its arguments, and tokens outside of URLs are the host's to redact.
 *
 * The core itself never puts an argument, an environment value or stdin into an error; a wrong path or option is named
 * by its field. Only "git.find" names the path of a git that does not run.
 *
 * THREADS. Every function may be called from any thread, also from inside a callback. The core holds no lock while a
 * callback runs. A callback must not throw, unwind or longjmp into the core. Never unload the library.
 *
 * MEMORY. What the host passes in is read only during the call. What a callback gets is valid only until it returns:
 * copy it. The host frees only what hc_call wrote (hc_free) and the handles it was given (hc_release): the versions of
 * "log.read", the lanes and the tickets.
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
 * result when the op had just finished. Any number of calls is fine, also for a finished or unknown op. It returns at
 * once, so it may be called on the UI thread: the processes are ended on another thread. */
void hc_cancel(uint64_t op);

/* Asks the host for something on behalf of an op. Runs on a thread of that op, which waits for the answer; so it never
 * runs after the op's final event. `context` is the one given to hc_set_host, `op_context` the one given to hc_start
 * (the id may not be known to the host yet, as with events). The message:
 *
 *   {"process_started":{"pid":123}}    The pid stays git's until the answer, also when git has already exited. An
 *                                      exited git counts as started: answer with success. A failure kills git and
 *                                      its children, and the op fails with "host_failed".
 *
 * Answer every request with hc_host_reply, from this callback or later from any thread. When the op is cancelled it no
 * longer waits. Its final event then says that the host can drop what it still does for the op. Nothing else ends the
 * wait: "timeout_ms" cannot fire during "process_started", though the time counts, so a late answer can end in
 * "timeout". */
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
 * A window of graph rows, as hc_log_rows writes it:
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
    uint32_t lanes;         /* 16  The most lanes a row of this version draws in. */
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
