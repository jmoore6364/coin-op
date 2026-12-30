using CoinOp.Documents;
using CoinOp.Documents.Vault;

namespace CoinOp.Api.IntegrationTests;

// Inventory (#30): personal ID documents. Pure rules, no database. Every number here is made up.
public sealed class VaultIdDocumentRulesTests
{
    [Theory]
    [InlineData(VaultDocumentType.Passport, true)]
    [InlineData(VaultDocumentType.DriversLicense, true)]
    [InlineData(VaultDocumentType.StateId, true)]
    [InlineData(VaultDocumentType.GovernmentId, true)]
    [InlineData(VaultDocumentType.License, false)]
    [InlineData(VaultDocumentType.W9, false)]
    [InlineData(VaultDocumentType.Other, false)]
    public void Passports_licenses_and_state_ids_are_id_documents(VaultDocumentType type, bool expected) =>
        VaultIdDocuments.IsIdDocument(type).ShouldBe(expected);

    [Theory]
    [InlineData("Passport 123456789")]
    [InlineData("Passport 123456")]
    [InlineData("License 123-456-789")]
    [InlineData("ID 123 45 6789")]
    [InlineData("Passport no. 1234.5678")]
    [InlineData("D1234567")]
    [InlineData("Driver's license D123-4567-8901")]
    [InlineData("X12345")]
    [InlineData("Passport AB 12345")]
    [InlineData("No 54321")]
    public void Titles_that_look_like_they_hold_a_number_are_caught(string title) =>
        VaultIdDocuments.LooksLikeIdNumber(title).ShouldBeTrue();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Passport")]
    [InlineData("Owner's passport")]
    [InlineData("Driver's license 2027")]
    [InlineData("Passport, renewed 2027-06-30")]
    [InlineData("State ID expires 6/30/2027")]
    [InlineData("Passport 30.06.2027")]
    [InlineData("Owner 12345")]
    [InlineData("Real ID card")]
    public void Plain_titles_and_dates_pass(string? title) =>
        VaultIdDocuments.LooksLikeIdNumber(title).ShouldBeFalse();

    [Fact]
    public void An_id_documents_title_and_holder_must_not_hold_the_number()
    {
        var errors = VaultIdDocuments.CheckLabels(VaultDocumentType.Passport, "Passport 123456789", "Owner D1234567");
        errors["title"].ShouldBe([VaultIdDocuments.NumberInTitle]);
        errors["holderLabel"].ShouldBe([VaultIdDocuments.NumberInHolder]);
        VaultIdDocuments.NumberInTitle.ShouldContain("number");

        VaultIdDocuments.CheckLabels(VaultDocumentType.DriversLicense, "Driver's license", "Owner").ShouldBeEmpty();
        VaultIdDocuments.CheckLabels(VaultDocumentType.StateId, null, null).ShouldBeEmpty();
        VaultIdDocuments.CheckLabels(VaultDocumentType.Passport, "Passport", new string('a', 61))["holderLabel"]
            .ShouldBe(["Keep the holder to 60 characters."]);
    }

    [Fact]
    public void Other_documents_keep_their_numbers_but_have_no_holder()
    {
        // A certificate's title may carry its policy number; the rule is only for ID documents.
        VaultIdDocuments.CheckLabels(VaultDocumentType.CertificateOfInsurance, "Policy 1234567", null).ShouldBeEmpty();
        VaultIdDocuments.CheckLabels(VaultDocumentType.W9, "Sample W-9", "Owner")["holderLabel"].ShouldHaveSingleItem();
        VaultIdDocuments.CheckLabels(VaultDocumentType.W9, "Sample W-9", "  ").ShouldBeEmpty();
    }

    [Fact]
    public void A_file_name_with_the_number_is_not_kept()
    {
        VaultIdDocuments.SafeFileName(VaultDocumentType.Passport, "passport-123456789.PDF").ShouldBe("passport.pdf");
        VaultIdDocuments.SafeFileName(VaultDocumentType.DriversLicense, "DL D1234567.jpg").ShouldBe("drivers-license.jpg");
        VaultIdDocuments.SafeFileName(VaultDocumentType.StateId, "scan 2027-06-30.png").ShouldBe("scan 2027-06-30.png");
        VaultIdDocuments.SafeFileName(VaultDocumentType.GovernmentId, "card.pdf").ShouldBe("card.pdf");
        VaultIdDocuments.DefaultTitle(VaultDocumentType.GovernmentId).ShouldBe("Government ID");
    }

    [Theory]
    [InlineData(null, 1, null)]
    [InlineData(1, 1, null)]
    [InlineData(2, 0, "A link to an ID document lasts 24 hours (1 day) at most.")]
    [InlineData(0, 0, "A link to an ID document lasts 24 hours (1 day) at most.")]
    [InlineData(30, 0, "A link to an ID document lasts 24 hours (1 day) at most.")]
    public void An_id_documents_link_lasts_a_day_at_most(int? days, int expected, string? error) =>
        VaultShareRules.IdLifetime(days).ShouldBe((expected, error));

    [Fact]
    public void An_id_document_listed_in_a_packet_is_left_out_with_a_warning()
    {
        var passport = new VaultDocument
        {
            Id = Guid.NewGuid(),
            EntityId = Guid.NewGuid(),
            Type = VaultDocumentType.Passport,
            Title = "Passport",
            Versions = [new VaultFileVersion { Number = 1 }],
        };

        var status = VaultPackets.StatusOf(passport, passport.EntityId, new DateOnly(2027, 1, 1));
        status.ShouldBe(VaultPacketItemStatus.IdDocument);
        VaultPackets.IsIncluded(status).ShouldBeFalse();
        VaultPackets.Warning(2, "Passport", status, null).ShouldBe("Passport (document 2) is an ID document. ID documents never go in a packet, so it is left out.");
    }
}
