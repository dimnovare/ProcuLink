using FluentAssertions;
using ProcuLink.Api.Helpers;
using Xunit;

namespace ProcuLink.Api.Tests.Security;

public sealed class FileNameSanitiserTests
{
    [Fact]
    public void A_long_name_is_shortened_and_keeps_its_extension()
    {
        var name = FileNameSanitiser.Sanitise(new string('a', 250) + ".pdf");

        name.Should().HaveLength(200).And.EndWith(".pdf");
    }
}
