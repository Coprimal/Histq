// CoAuthors: the `Co-authored-by` trailers of a message's last paragraph, once each, without the author. The fixture's
// paragraph and key rules match `git log --format='%(trailers:key=Co-authored-by,valueonly)'` on the same message.
import Foundation
import HistqCore
import Testing

struct CoAuthorsTests {
    @Test("reads the last paragraph's co-authors, case-insensitive key, once each, without the author")
    func lastParagraph() {
        let body = """
            Fix the thing.

            Co-authored-by: Early <early@example.com>
            is not a trailer: not the last paragraph.

            Signed-off-by: Ann <ann@example.com>
            Co-Authored-By: Claude <noreply@anthropic.com>\r
            co-authored-by: Cursor Agent <cursoragent@cursor.com>
            Co-authored-by: Ann <ANN@example.com>
            Co-authored-by: Claude <NoReply@anthropic.com>
            Co-authored-by: no email
            Co-authored-by: Octo Cat <1+octocat@users.noreply.github.com>

            """
        #expect(CoAuthors.parse(body: body, authorEmail: "ann@example.com") == [
            CoAuthor(name: "Claude", email: "noreply@anthropic.com"),
            CoAuthor(name: "Cursor Agent", email: "cursoragent@cursor.com"),
            CoAuthor(name: "Octo Cat", email: "1+octocat@users.noreply.github.com"),
        ])
    }

    @Test("no trailers, an empty body, a nameless co-author")
    func edges() {
        #expect(CoAuthors.parse(body: "", authorEmail: "a@b").isEmpty)
        #expect(CoAuthors.parse(body: "Just text.\n\nMore text.", authorEmail: "a@b").isEmpty)
        #expect(CoAuthors.parse(body: "Co-authored-by: <x@y>", authorEmail: "a@b") == [CoAuthor(name: "x@y", email: "x@y")])
    }
}
