using System.Text.Json;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Application.Signatures;
using PedagoraPilot.Domain.Catalog;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Domain.Learning;
using PedagoraPilot.Domain.Signatures;
using PedagoraPilot.Domain.Training;
using PedagoraPilot.Domain.Training.Delivery;
using PedagoraPilot.Infrastructure.Persistence.Repositories;
using PedagoraPilot.Security.Contracts;
using Xunit;

namespace PedagoraPilot.IntegrationTests;

[Collection(PostgresCollection.Name)]
public sealed class AttendanceHoursReadRegressionTests(PostgresFixture fixture)
{
    [Fact]
    public async Task Private_totals_and_session_rows_use_only_current_tenant_participant_and_valid_signature()
    {
        await using var db = fixture.CreateContext();
        var ct = CancellationToken.None;
        var org = Guid.NewGuid();
        var site = Guid.NewGuid();
        var trainer = Guid.NewGuid();
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();
        var offering = ProgramOffering.Create(site, Guid.NewGuid());
        var cohort = Cohort.Create(org, site, offering.Id, Guid.NewGuid(), $"SIG-{Guid.NewGuid():N}"[..18],
            "Signature regression", new DateOnly(2024, 1, 1), new DateOnly(2025, 12, 31), 10, trainer, "Trainer");
        var personA = Person.Create("Learner", "A", $"a-{Guid.NewGuid():N}@example.test", null, null);
        var personB = Person.Create("Learner", "B", $"b-{Guid.NewGuid():N}@example.test", null, null);
        var profileA = LearnerProfile.Create(personA.Id, userA);
        var profileB = LearnerProfile.Create(personB.Id, userB);
        var a = Enrollment.Create(org, profileA.Id, cohort.Id, cohort.StartDate);
        var b = Enrollment.Create(org, profileB.Id, cohort.Id, cohort.StartDate);
        db.ProgramOfferings.Add(offering);
        db.Cohorts.Add(cohort);
        db.People.AddRange(personA, personB);
        db.LearnerProfiles.AddRange(profileA, profileB);
        db.Enrollments.AddRange(a, b);

        var start = new DateTimeOffset(2025, 1, 2, 9, 0, 0, TimeSpan.Zero);
        TrainingSession Session(DateTimeOffset begins, EnrollmentId[]? participants = null) =>
            TrainingSession.Create(org, site, cohort.Id, TrainingSessionType.Classroom, TrainingSessionModality.Onsite,
                "Attendance", begins, begins.AddHours(1), "Europe/Paris", trainer.ToString("D"),
                audienceMode: participants is null ? SessionAudienceMode.WholeCohort : SessionAudienceMode.SelectedEnrollments,
                participantEnrollmentIds: participants);
        AttendanceSheet Sheet(TrainingSession session, int minutesA, int minutesB)
        {
            var sheet = AttendanceSheet.Create(org, session.Id, cohort.Id, 60, [a.Id, b.Id]);
            sheet.Record(a.Id, minutesA > 0 ? AttendanceStatus.Present : AttendanceStatus.Absent,
                null, null, minutesA, false, null);
            sheet.Record(b.Id, minutesB > 0 ? AttendanceStatus.Present : AttendanceStatus.Absent,
                null, null, minutesB, false, null);
            sheet.MarkRecorded();
            db.AttendanceSheets.Add(sheet);
            return sheet;
        }
        SignatureEnvelope Signed(TrainingSession session, AttendanceSheet sheet, EnrollmentId enrollment,
            Guid signer, long version)
        {
            var entry = sheet.Entries.Single(x => x.EnrollmentId == enrollment);
            var snapshot = JsonSerializer.Serialize(new
            {
                SessionId = session.Id.Value, EnrollmentId = enrollment.Value,
                session.StartsAtUtc, session.EndsAtUtc, Status = entry.Status.ToString(),
                entry.PresentMinutes, entry.MissedMinutes, entry.ArrivalAtUtc, entry.DepartureAtUtc
            });
            var at = session.EndsAtUtc.AddMinutes(1);
            var envelope = SignatureEnvelope.CreateDraft(org, site, cohort.Id.Value, enrollment, signer,
                SignatureSourceType.Attendance, session.Id.Value, version, snapshot, trainer.ToString("D"), at);
            envelope.Request(at, at.AddDays(1));
            envelope.MarkViewed(at.AddMinutes(1));
            envelope.Sign(at.AddMinutes(2), "test-evidence");
            return envelope;
        }
        var whole = Session(start); whole.Complete();
        var selectedA = Session(start.AddDays(1), [a.Id]); selectedA.Complete();
        var selectedB = Session(start.AddDays(2), [b.Id]); selectedB.Complete();
        var cancelled = Session(start.AddDays(3)); cancelled.Cancel();
        var absent = Session(start.AddDays(4)); absent.Complete();
        var noSheet = Session(start.AddDays(5)); noSheet.Complete();
        var future = Session(DateTimeOffset.UtcNow.AddDays(3));
        db.TrainingSessions.AddRange(whole, selectedA, selectedB, cancelled, absent, noSheet, future);
        var wholeSheet = Sheet(whole, 60, 30);
        var aSheet = Sheet(selectedA, 45, 50); // stale row for B must not be visible/countable
        Sheet(selectedB, 50, 30); // stale row for A must not be visible/countable
        Sheet(cancelled, 60, 60);
        Sheet(absent, 0, 0);
        Sheet(future, 60, 60);
        db.SignatureEnvelopes.AddRange(Signed(whole, wholeSheet, a.Id, userA, wholeSheet.Version),
            Signed(selectedA, aSheet, a.Id, userA, aSheet.Version - 1),
            Signed(whole, wholeSheet, b.Id, userA, wholeSheet.Version)); // wrong signer for B
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        GetMyLearnerAttendanceHoursQueryHandler Total(ICurrentUser u) => new(u,
            new LearnerProfileRepository(db), new EnrollmentRepository(db), new TrainingSessionRepository(db),
            new AttendanceSheetRepository(db), new SignatureEnvelopeRepository(db), new CohortRepository(db), new ProgramOfferingRepository(db));
        GetSessionAttendanceHoursQueryHandler Detail(ICurrentUser u) => new(new SignatureEnvelopeRepository(db),
            new TrainingSessionRepository(db), new AttendanceSheetRepository(db), new CohortRepository(db),
            new ProgramOfferingRepository(db), new CohortTrainerAssignmentRepository(db), u,
            new LearnerProfileRepository(db), new EnrollmentRepository(db));
        var readerA = new Reader(userA, org, student: true);
        var readerB = new Reader(userB, org, student: true);
        var summaryA = await Total(readerA).Handle(new(), ct);
        Assert.Equal(105, summaryA.RealizedMinutes);
        Assert.Equal(60, summaryA.ConfirmedMinutes);
        Assert.Equal(45, summaryA.AwaitingMinutes);
        Assert.Equal(summaryA, await Total(readerA).Handle(new(cohort.Id.Value), ct));
        await Assert.ThrowsAsync<ForbiddenApplicationException>(() => Total(readerA).Handle(new(Guid.NewGuid()), ct));
        var summaryB = await Total(readerB).Handle(new(), ct);
        Assert.Equal(60, summaryB.RealizedMinutes);
        Assert.Equal(0, summaryB.ConfirmedMinutes);
        Assert.Equal(60, summaryB.AwaitingMinutes);
        var personal = await Detail(readerA).Handle(new(whole.Id, true), ct);
        Assert.Equal(a.Id.Value, Assert.Single(personal.Rows).EnrollmentId);
        Assert.Equal(60, personal.ConfirmedMinutes);
        var stale = await Detail(readerA).Handle(new(selectedA.Id, true), ct);
        Assert.Equal(45, stale.RealizedMinutes);
        Assert.Equal(0, stale.ConfirmedMinutes);
        Assert.Equal(0, (await Detail(readerA).Handle(new(cancelled.Id, true), ct)).RealizedMinutes);
        Assert.Equal(0, (await Detail(readerA).Handle(new(absent.Id, true), ct)).RealizedMinutes);
        Assert.Equal(0, (await Detail(readerA).Handle(new(future.Id, true), ct)).RealizedMinutes);
        Assert.Empty((await Detail(readerA).Handle(new(noSheet.Id, true), ct)).Rows);
        await Assert.ThrowsAsync<ForbiddenApplicationException>(() => Detail(readerA).Handle(new(selectedB.Id, true), ct));
        await Assert.ThrowsAsync<ForbiddenApplicationException>(() => Detail(readerA).Handle(new(whole.Id, false), ct));
        await Assert.ThrowsAsync<ForbiddenApplicationException>(() => Detail(new Reader(userA, Guid.NewGuid(), true)).Handle(new(whole.Id, true), ct));
        await Assert.ThrowsAsync<ForbiddenApplicationException>(() => Detail(new Reader(userA, org, true, scopeAllowed: false)).Handle(new(whole.Id, true), ct));
        await Assert.ThrowsAsync<ForbiddenApplicationException>(() => Total(new Reader(userA, org, true, scopeAllowed: false)).Handle(new(), ct));
        await Assert.ThrowsAsync<ForbiddenApplicationException>(() => Total(new Reader(userA, org, true, view: false)).Handle(new(), ct));
        await Assert.ThrowsAsync<ForbiddenApplicationException>(() => Total(new Reader(Guid.NewGuid(), org, true)).Handle(new(), ct));
        var staff = new Reader(trainer, org, false);
        await Assert.ThrowsAsync<ForbiddenApplicationException>(() => Total(staff).Handle(new(), ct));
        var staffSummary = await Detail(staff).Handle(new(whole.Id, false), ct);
        Assert.Collection(staffSummary.Rows.OrderBy(x => x.EnrollmentId),
            first => Assert.Contains(first.EnrollmentId, new[] { a.Id.Value, b.Id.Value }),
            second => Assert.Contains(second.EnrollmentId, new[] { a.Id.Value, b.Id.Value }));
        Assert.Equal(90, staffSummary.RealizedMinutes);
        Assert.Equal(60, staffSummary.ConfirmedMinutes);
        Assert.Equal(30, staffSummary.AwaitingMinutes);
        await Assert.ThrowsAsync<ForbiddenApplicationException>(() => Detail(new Reader(Guid.NewGuid(), org, false)).Handle(new(whole.Id, false), ct));
        Assert.Empty(db.ChangeTracker.Entries()); // every read is no-tracking
    }

    private sealed class Reader(Guid id, Guid organizationId, bool student, bool scopeAllowed = true, bool view = true) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public Guid? UserId => id;
        public Guid? OrganizationId => organizationId;
        public string? Application => "pedagora-pilot";
        public string? Email => null;
        public string? DisplayName => null;
        public IReadOnlySet<string> Roles => new HashSet<string> { student ? PedagoraPilotRoleCodes.Student : PedagoraPilotRoleCodes.Trainer };
        public IReadOnlySet<string> Permissions => view ? new HashSet<string> { PedagoraPilotPermissionCodes.Signatures.View } : new HashSet<string>();
        public bool IsPlatformAdministrator => false;
        public IReadOnlyCollection<ContextualScopeAssignment> ContextualScopes => Array.Empty<ContextualScopeAssignment>();
        public bool HasContextualScopeRestrictions => !scopeAllowed;
        public bool HasPermission(string permission) => Permissions.Contains(permission);
        public bool CanViewSite(Guid siteId) => scopeAllowed;
        public bool CanManageSite(Guid siteId) => false;
        public bool CanViewProgram(Guid siteId, Guid programId) => scopeAllowed;
        public bool CanManageProgram(Guid siteId, Guid programId) => false;
        public bool CanViewCohort(Guid siteId, Guid programId, Guid cohortId) => scopeAllowed;
        public bool CanManageCohort(Guid siteId, Guid programId, Guid cohortId) => false;
        public bool CanViewExam(Guid siteId, Guid programId, Guid cohortId, Guid examSessionId) => scopeAllowed;
        public bool CanManageExam(Guid siteId, Guid programId, Guid cohortId, Guid examSessionId) => false;
    }
}
