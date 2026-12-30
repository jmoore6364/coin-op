using CoinOp.Documents;
using CoinOp.Documents.Vault;

namespace CoinOp.Api.IntegrationTests;

// Inventory (#28): vendor packet rules. Pure, no database.
public sealed class VaultPacketRulesTests
{
    private static readonly Guid Entity = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly DateOnly Today = new(2026, 12, 30);

    private static VaultDocument Doc(DateOnly? expiresOn = null, bool deleted = false, Guid? entity = null, bool noFile = false) => new()
    {
        Id = Guid.NewGuid(),
        EntityId = entity ?? Entity,
        Title = "Sample",
        ExpiresOn = expiresOn,
        DeletedAt = deleted ? DateTimeOffset.UnixEpoch : null,
        Versions = noFile ? [] : [new VaultFileVersion { Number = 1, FileName = "sample.pdf", ContentType = VaultFiles.Pdf }],
    };

    [Fact]
    public void A_template_needs_a_name_and_one_to_25_different_documents()
    {
        var a = Guid.NewGuid();
        VaultPackets.CheckTemplate("Sample Client vendor packet", null, [a]).ShouldBeEmpty();
        VaultPackets.CheckTemplate(" ", null, [a])["name"].ShouldBe(["Give the packet a name."]);
        VaultPackets.CheckTemplate(null, null, [a]).ShouldContainKey("name");
        VaultPackets.CheckTemplate(new string('x', 120), new string('y', 120), [a]).ShouldBeEmpty();
        VaultPackets.CheckTemplate(new string('x', 121), null, [a])["name"].ShouldBe(["Keep the name to 120 characters."]);
        VaultPackets.CheckTemplate("Sample", new string('y', 121), [a])["recipientLabel"].ShouldBe(["Keep the recipient to 120 characters."]);
        VaultPackets.CheckTemplate("Sample", null, null)["documentIds"].ShouldBe(["Choose at least one document."]);
        VaultPackets.CheckTemplate("Sample", null, [])["documentIds"].ShouldBe(["Choose at least one document."]);
        VaultPackets.CheckTemplate("Sample", null, [a, a])["documentIds"].ShouldBe(["A document can be in a packet only once."]);
        VaultPackets.CheckTemplate("Sample", null, Enumerable.Range(0, 25).Select(_ => Guid.NewGuid()).ToList()).ShouldBeEmpty();
        VaultPackets.CheckTemplate("Sample", null, Enumerable.Range(0, 26).Select(_ => Guid.NewGuid()).ToList())["documentIds"]
            .ShouldBe(["A packet holds at most 25 documents."]);
    }

    [Fact]
    public void An_empty_recipient_is_none()
    {
        VaultPackets.CleanRecipient(null).ShouldBeNull();
        VaultPackets.CleanRecipient("   ").ShouldBeNull();
        VaultPackets.CleanRecipient("  Sample Client ").ShouldBe("Sample Client");
    }

    [Fact]
    public void Each_listed_document_is_ready_expired_deleted_or_missing()
    {
        VaultPackets.StatusOf(Doc(), Entity, Today).ShouldBe(VaultPacketItemStatus.Ready);
        VaultPackets.StatusOf(Doc(Today), Entity, Today).ShouldBe(VaultPacketItemStatus.Ready);
        VaultPackets.StatusOf(Doc(Today.AddDays(-1)), Entity, Today).ShouldBe(VaultPacketItemStatus.Expired);
        VaultPackets.StatusOf(Doc(Today.AddDays(-1), deleted: true), Entity, Today).ShouldBe(VaultPacketItemStatus.Deleted);
        VaultPackets.StatusOf(null, Entity, Today).ShouldBe(VaultPacketItemStatus.Missing);
        VaultPackets.StatusOf(Doc(entity: Guid.NewGuid()), Entity, Today).ShouldBe(VaultPacketItemStatus.Missing);
        VaultPackets.StatusOf(Doc(noFile: true), Entity, Today).ShouldBe(VaultPacketItemStatus.Missing);

        VaultPackets.IsIncluded(VaultPacketItemStatus.Ready).ShouldBeTrue();
        VaultPackets.IsIncluded(VaultPacketItemStatus.Expired).ShouldBeTrue();
        VaultPackets.IsIncluded(VaultPacketItemStatus.Deleted).ShouldBeFalse();
        VaultPackets.IsIncluded(VaultPacketItemStatus.Missing).ShouldBeFalse();
    }

    [Fact]
    public void Warnings_say_what_is_left_out_and_what_goes_in_expired()
    {
        VaultPackets.Warning(1, "Sample W-9", VaultPacketItemStatus.Ready, null).ShouldBeNull();
        VaultPackets.Warning(2, null, VaultPacketItemStatus.Missing, null).ShouldBe("Document 2 is no longer in Inventory. It is left out.");
        VaultPackets.Warning(3, "Sample COI", VaultPacketItemStatus.Deleted, null).ShouldBe("Sample COI (document 3) was deleted. It is left out.");
        VaultPackets.Warning(4, "Sample license", VaultPacketItemStatus.Expired, new DateOnly(2026, 1, 5))
            .ShouldBe("Sample license (document 4) expired on 2026-01-05. It goes in as it is.");
    }

    [Fact]
    public void Entry_names_sort_in_the_packets_order_and_are_safe()
    {
        VaultPackets.EntryName(1, 4, "Sample W-9", "w9 scan.PDF", VaultFiles.Pdf).ShouldBe("01 - Sample W-9.pdf");
        VaultPackets.EntryName(12, 12, "Sample COI", "coi.png", VaultFiles.Png).ShouldBe("12 - Sample COI.png");
        VaultPackets.EntryName(3, 4, "Sample photo", "id.jpeg", VaultFiles.Jpeg).ShouldBe("03 - Sample photo.jpeg");
        // An extension that does not fit the checked type gets the type's own.
        VaultPackets.EntryName(2, 4, "Sample photo", "id.exe", VaultFiles.Jpeg).ShouldBe("02 - Sample photo.jpg");
        VaultPackets.EntryName(2, 4, "Sample sheet", "noext", VaultFiles.Xlsx).ShouldBe("02 - Sample sheet.xlsx");
        VaultPackets.EntryName(1, 2, "../a\\b:c*?\"<>|\td", "x.pdf", VaultFiles.Pdf).ShouldBe("01 - .. a b c d.pdf");
        VaultPackets.EntryName(1, 1, "   ", "x.pdf", VaultFiles.Pdf).ShouldBe("01 - Document.pdf");
        VaultPackets.EntryName(1, 1, "Ends with dots...", "x.pdf", VaultFiles.Pdf).ShouldBe("01 - Ends with dots.pdf");
        VaultPackets.EntryName(1, 1, new string('a', 200), "x.pdf", VaultFiles.Pdf).ShouldBe($"01 - {new string('a', 80)}.pdf");
    }

    [Fact]
    public void The_zip_is_named_after_the_packet()
    {
        VaultPackets.ZipName("Sample Client vendor packet").ShouldBe("Sample Client vendor packet.zip");
        VaultPackets.ZipName("Sample / Client").ShouldBe("Sample Client.zip");
        VaultPackets.ZipName("").ShouldBe("Packet.zip");
    }
}
