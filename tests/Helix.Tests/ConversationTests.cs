using System.Text;
using Helix;
using Helix.Processing;

namespace Helix.Tests;

public class ConversationTests
{
    [Fact]
    public void Chat_turns_are_separated_by_party()
    {
        var blocks = new[]
        {
            Line("p1", "Can you send the file?", 20, 40),
            Line("p2", "Yes, sending it now.", 280, 80),
            Line("p3", "Thank you.", 20, 120)
        };

        var segmented = Conversation.segment(blocks, 500);
        Assert.Equal(3, segmented.Length);
        Assert.All(segmented, block => Assert.Equal(ElementType.Message, block.Type));
        Assert.Equal("left", segmented[0].Message.Party);
        Assert.Equal("right", segmented[1].Message.Party);
        Assert.Equal("left", segmented[2].Message.Party);

        var page = new Page { Number = 1, Width = 500, Height = 400, Blocks = segmented };
        var units = StructuralUnits.buildDocument(128000, [page]);
        Assert.Equal(3, units.Count(unit => unit.Kind == ElementType.Message));
        Assert.Contains(units, unit => unit.Text.Contains("left:", StringComparison.Ordinal) && unit.Text.Contains("Can you send the file?", StringComparison.Ordinal));
        Assert.Contains(units, unit => unit.Text.Contains("right:", StringComparison.Ordinal) && unit.Text.Contains("Yes, sending it now.", StringComparison.Ordinal));

        var identified = segmented.Select((block, index) =>
        {
            block.Id = "m" + index;
            return block;
        }).ToArray();
        page.Blocks = identified;
        var lexemes = Lexer.analyze(null, HelixConfiguration.Default, page);
        Assert.Contains(lexemes, lexeme => lexeme.ElementId == "m0" && lexeme.Surface.Contains("file", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(lexemes, lexeme => lexeme.ElementId == "m0" && lexeme.Surface.Contains("sending", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(lexemes, lexeme => lexeme.ElementId == "m1" && lexeme.Surface.Contains("sending", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Merged_email_header_lines_still_separate_the_quoted_reply()
    {
        var block = Line("h", "From: alex@example.com\nSubject: Contract review\nPlease review the attached draft.\nOn Monday, sam@example.com wrote:\n> The draft is ready.", 20, 20);
        var segmented = Conversation.segment([block], 500);
        var messages = segmented.Where(item => item.Type == ElementType.Message).ToArray();
        Assert.Equal(2, messages.Length);
        Assert.Equal(MessageRole.Quoted, messages[1].Message.Role);
    }

    [Fact]
    public void Email_screenshot_keeps_a_quoted_reply_separate()
    {
        var blocks = new[]
        {
            Line("h1", "From: alex@example.com", 20, 20),
            Line("h2", "Subject: Contract review", 20, 40),
            Line("b1", "Please review the attached draft.", 20, 70),
            Line("q1", "On Monday, sam@example.com wrote:", 20, 110),
            Line("q2", "> The draft is ready.", 20, 130)
        };

        var segmented = Conversation.segment(blocks, 500);
        var messages = segmented.Where(block => block.Type == ElementType.Message).ToArray();
        Assert.Equal(2, messages.Length);
        Assert.Equal(MessageRole.Email, messages[0].Message.Role);
        Assert.Equal("alex@example.com", messages[0].Message.Party);
        Assert.Equal("Contract review", messages[0].Message.Subject);
        Assert.Contains("Please review the attached draft.", messages[0].Message.Body);
        Assert.Equal(MessageRole.Quoted, messages[1].Message.Role);
        Assert.Contains("The draft is ready.", messages[1].Message.Body);
    }

    [Fact]
    public async Task Email_file_extracts_sender_subject_and_quoted_reply()
    {
        var eml = """
            From: alex@example.com
            To: sam@example.com
            Subject: Contract review
            Date: Mon, 28 Dec 2026 09:00:00 -0600
            Content-Type: text/plain; charset=utf-8

            Please review the attached draft.
            On Monday, sam@example.com wrote:
            > The draft is ready.
            """;
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(eml.Replace("\n", "\r\n")));
        var result = await new HelixExtractor().ExtractAsync(stream, HelixConfiguration.Default);
        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.Equal("eml", result.Document.Format);
        var messages = result.Document.Pages.SelectMany(page => page.Blocks).Where(block => block.Type == ElementType.Message).ToArray();
        Assert.Contains(messages, message => message.Message.Party.Contains("alex@example.com", StringComparison.Ordinal) && message.Message.Subject == "Contract review");
        Assert.Contains(messages, message => message.Message.Role == MessageRole.Quoted && message.Message.Body.Contains("The draft is ready.", StringComparison.Ordinal));
        Assert.Contains(result.Document.Embeddings, unit => unit.Kind == ElementType.Message && unit.Text.Contains("alex@example.com", StringComparison.Ordinal));
        var current = messages.First(message => message.Message.Role == MessageRole.Email);
        Assert.Contains(result.Document.Lexemes, lexeme => lexeme.ElementId == current.Id && lexeme.Surface.Contains("review", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Document.Lexemes, lexeme => lexeme.ElementId == current.Id && lexeme.Surface.Contains("ready", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task French_email_reply_is_a_quoted_message()
    {
        var eml = """
            From: alex@example.com
            Subject: Audience
            Content-Type: text/plain; charset=utf-8

            Merci pour le projet.
            Le lundi, sam@example.com a écrit :
            > Le projet est prêt.
            """;
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(eml.Replace("\n", "\r\n")));
        var result = await new HelixExtractor().ExtractAsync(stream, HelixConfiguration.Default);
        Assert.True(result.Succeeded, result.Error?.Message);
        var messages = result.Document.Pages.SelectMany(page => page.Blocks).Where(block => block.Type == ElementType.Message).ToArray();
        Assert.Contains(messages, message => message.Message.Role == MessageRole.Quoted && message.Message.Body.Contains("Le projet est prêt.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Html_email_drops_script_text()
    {
        var eml = """
            From: alex@example.com
            Subject: Notice
            Content-Type: text/html; charset=utf-8

            <html><body><p>The hearing is Friday.</p><script>alert('no')</script></body></html>
            """;
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(eml.Replace("\n", "\r\n")));
        var result = await new HelixExtractor().ExtractAsync(stream, HelixConfiguration.Default);
        Assert.True(result.Succeeded, result.Error?.Message);
        var text = string.Join("\n", result.Document.Pages.SelectMany(page => page.Blocks).Select(block => block.Text));
        Assert.Contains("The hearing is Friday.", text);
        Assert.DoesNotContain("alert", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Email_attachment_name_is_recorded_and_bytes_are_not_executed()
    {
        var eml = """
            From: alex@example.com
            Subject: Files
            MIME-Version: 1.0
            Content-Type: multipart/mixed; boundary="sep"

            --sep
            Content-Type: text/plain

            See the attached note.
            --sep
            Content-Type: application/octet-stream
            Content-Disposition: attachment; filename="payload.bin"
            Content-Transfer-Encoding: base64

            AQID
            --sep--
            """;
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(eml.Replace("\n", "\r\n")));
        var result = await new HelixExtractor().ExtractAsync(stream, HelixConfiguration.Default);
        Assert.True(result.Succeeded, result.Error?.Message);
        var blocks = result.Document.Pages.SelectMany(page => page.Blocks).ToArray();
        Assert.Contains(blocks, block => block.Type == ElementType.Annotation && block.Text.Contains("payload.bin", StringComparison.Ordinal));
        Assert.DoesNotContain(blocks, block => block.Text.Contains("AQID", StringComparison.Ordinal));
    }

    [Fact]
    public void Ordinary_screenshot_text_stays_in_paragraphs()
    {
        var blocks = new[]
        {
            Line("p1", "Quarterly revenue rose in the western region.", 40, 40),
            Line("p2", "Operating costs were unchanged.", 42, 80)
        };
        var segmented = Conversation.segment(blocks, 500);
        Assert.All(segmented, block => Assert.Equal(ElementType.Paragraph, block.Type));
    }

    private static Block Line(string id, string text, double x, double y)
    {
        var block = Elements.create(ElementType.Paragraph, text, new BoundingBox { X = x, Y = y, Width = 160, Height = 16 }, 1, Elements.source("test"));
        block.Id = id;
        return block;
    }
}
