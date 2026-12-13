using System.Text.Json;
using DomainRelay.Abstractions;
using PedagoraPilot.Application.Abstractions.Messaging;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Domain.Catalog;

namespace PedagoraPilot.Application.Catalog.Referentials;

// Full curriculum only: arrêté du 11 avril 2022, annexes II/III; RNCP36542.
// Concise authoring labels; specialist structure remains authoritative.
public static class DeaTemplateInitialization
{
    public static bool Matches(string? family, string? code) =>
        string.Equals(family, "EMERGENCY_MEDICAL", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(code?.Trim(), "RNCP36542", StringComparison.OrdinalIgnoreCase);

    public static JsonElement BuildStructure() => JsonDocument.Parse("""
{
  "totalHours": 801,
  "instituteHours": 556,
  "internshipHours": 245,
  "pedagogicalFollowupHours": 3,
  "blocks": [
    {
      "code": "BC01",
      "label": "Prise en soin du patient",
      "competencyNumbers": [
        1,
        2,
        3
      ]
    },
    {
      "code": "BC02",
      "label": "Données cliniques et soins adaptés, dont urgence",
      "competencyNumbers": [
        4,
        5
      ]
    },
    {
      "code": "BC03",
      "label": "Transport sanitaire sécurisé",
      "competencyNumbers": [
        6,
        7
      ]
    },
    {
      "code": "BC04",
      "label": "Entretien du matériel et des installations",
      "competencyNumbers": [
        8,
        9
      ]
    },
    {
      "code": "BC05",
      "label": "Travail en équipe, informations, qualité et risques",
      "competencyNumbers": [
        10,
        11
      ]
    }
  ],
  "competencies": [
    {
      "code": "C01",
      "label": "Communication et accompagnement du patient et de son entourage",
      "number": 1,
      "kind": "Professional"
    },
    {
      "code": "C02",
      "label": "Installation et déplacements du patient",
      "number": 2,
      "kind": "Professional"
    },
    {
      "code": "C03",
      "label": "Soins d’hygiène et de confort",
      "number": 3,
      "kind": "Professional"
    },
    {
      "code": "C04",
      "label": "Appréciation de l’état clinique",
      "number": 4,
      "kind": "Professional"
    },
    {
      "code": "C05",
      "label": "Soins adaptés, notamment urgents",
      "number": 5,
      "kind": "Professional"
    },
    {
      "code": "C06",
      "label": "Préparation, contrôle et entretien du véhicule sanitaire",
      "number": 6,
      "kind": "Professional"
    },
    {
      "code": "C07",
      "label": "Conduite adaptée à l’état du patient et sécurité routière",
      "number": 7,
      "kind": "Professional"
    },
    {
      "code": "C08",
      "label": "Entretien du matériel et prévention des risques",
      "number": 8,
      "kind": "Professional"
    },
    {
      "code": "C09",
      "label": "Traitement et traçabilité des anomalies",
      "number": 9,
      "kind": "Professional"
    },
    {
      "code": "C10",
      "label": "Transmission des informations et des savoir-faire",
      "number": 10,
      "kind": "Professional"
    },
    {
      "code": "C11",
      "label": "Organisation, coopération et amélioration des pratiques",
      "number": 11,
      "kind": "Professional"
    }
  ],
  "modules": [
    {
      "code": "M01",
      "label": "Communication et accompagnement",
      "number": 1,
      "hours": 70,
      "competencyNumbers": [
        1
      ]
    },
    {
      "code": "M02",
      "label": "Installation et déplacements",
      "number": 2,
      "hours": 70,
      "competencyNumbers": [
        2
      ]
    },
    {
      "code": "M03",
      "label": "Hygiène et confort",
      "number": 3,
      "hours": 35,
      "competencyNumbers": [
        3
      ]
    },
    {
      "code": "M04",
      "label": "État clinique",
      "number": 4,
      "hours": 105,
      "competencyNumbers": [
        4
      ]
    },
    {
      "code": "M05",
      "label": "Soins adaptés et urgence",
      "number": 5,
      "hours": 105,
      "competencyNumbers": [
        5
      ]
    },
    {
      "code": "M06",
      "label": "Préparation du véhicule",
      "number": 6,
      "hours": 7,
      "competencyNumbers": [
        6
      ]
    },
    {
      "code": "M07",
      "label": "Conduite sanitaire",
      "number": 7,
      "hours": 21,
      "competencyNumbers": [
        7
      ]
    },
    {
      "code": "M08",
      "label": "Entretien du matériel et des installations",
      "number": 8,
      "hours": 35,
      "competencyNumbers": [
        8,
        9
      ]
    },
    {
      "code": "M09",
      "label": "Transmission des informations",
      "number": 9,
      "hours": 35,
      "competencyNumbers": [
        10
      ]
    },
    {
      "code": "M10",
      "label": "Travail en équipe, qualité et gestion des risques",
      "number": 10,
      "hours": 70,
      "competencyNumbers": [
        11
      ]
    }
  ],
  "stages": [
    {
      "label": "Médecine d’urgence adulte/enfant (urgences, SAMU-SMUR)",
      "hours": 70
    },
    {
      "label": "Entreprise de transport sanitaire",
      "hours": 70
    },
    {
      "label": "Structures de soins selon projet pédagogique",
      "hours": 105
    }
  ],
  "assessmentByBlock": [
    {
      "block": "BC01",
      "modes": [
        "Pratique simulée (patient âgé, handicapé ou appareillé)",
        "Évaluation en stage"
      ]
    },
    {
      "block": "BC02",
      "modes": [
        "Attestation GSU 2",
        "Pratique simulée",
        "Évaluation en stage"
      ]
    },
    {
      "block": "BC03",
      "modes": [
        "Évaluation en entreprise de transport sanitaire"
      ]
    },
    {
      "block": "BC04",
      "modes": [
        "Étude de situation (simulation possible)",
        "Évaluation en stage"
      ]
    },
    {
      "block": "BC05",
      "modes": [
        "Étude de situation (simulation possible)",
        "Évaluation en stage"
      ]
    }
  ]
}
""").RootElement.Clone();

    public static void FillIdentity(ReferentialVersion v) => v.SetRegulatoryIdentity(
        v.Registry ?? "RNCP", v.QualificationLevel ?? "3", v.Certifier ?? "Ministère chargé de la santé",
        v.NsfCode ?? "331", v.Formacode ?? "31815", v.PreviousCertificationCode ?? "RNCP4812",
        v.OfficialSource ?? "https://www.francecompetences.fr/recherche/rncp/36542/",
        v.RegulatoryFrom ?? new DateOnly(2022,6,1), v.RegulatoryTo ?? new DateOnly(2027,6,1));

    internal static async Task FillAsync(ReferentialVersion v, string? family, Guid? organizationId,
        IDeaReferentialStructureRepository structures, CancellationToken ct)
    {
        if (!Matches(family, v.CertificationCode)) return;
        if (v.Status != ReferentialVersionStatus.Draft) throw new ConflictApplicationException(ErrorKeys.ReferentialVersionNotDraft);
        FillIdentity(v);
        // Never overwrite an existing structure, even an incomplete draft.
        if (v.TotalHours != 801 || await structures.ByVersionAsync(v.Id, false, ct) is not null) return;
        var content = BuildStructure();
        DeaStructureValidation.Validate(content);
        var now = DateTime.UtcNow;
        now = new DateTime(now.Ticks - now.Ticks % 10, DateTimeKind.Utc);
        v.RegisterDeaStructureChange(organizationId, now);
        await structures.AddAsync(DeaReferentialStructure.Create(v.Id, content.GetRawText(), now), ct);
    }
}

public sealed record ApplyDeaTemplateCommand(Guid VersionId, long ExpectedRevision) : ICommand<RegulatoryIdentityResult>, ISerializableTransactionalRequest;
public sealed class ApplyDeaTemplateCommandHandler(ICurrentUser current, IReferentialVersionRepository versions,
    IReferentialRepository refs, IProgramOfferingRepository offerings, ITrainingSiteRepository sites,
    ITrainingProgramRepository programs, IProgramFamilyRepository families, IDeaReferentialStructureRepository structures) : IRequestHandler<ApplyDeaTemplateCommand, RegulatoryIdentityResult>
{
    public async Task<RegulatoryIdentityResult> Handle(ApplyDeaTemplateCommand r, CancellationToken ct)
    {
        var v = await RegulatoryIdentityAccess.Load(r.VersionId, true, current, versions, refs, offerings, sites, programs, ct);
        if (v.Status != ReferentialVersionStatus.Draft) throw new ConflictApplicationException(ErrorKeys.ReferentialVersionNotDraft);
        if (v.Version != r.ExpectedRevision) throw new ConflictApplicationException(ErrorKeys.ConcurrencyConflict);
        var program = await ReferentialModulesAccess.Program(v, refs, programs, ct);
        var family = await families.GetByIdAsync(program.FamilyId, false, ct);
        if (!DeaTemplateInitialization.Matches(family?.Code, v.CertificationCode))
            throw new ConflictApplicationException("REFERENTIAL_TEMPLATE_DEA_ONLY");
        await DeaTemplateInitialization.FillAsync(v, family?.Code, program.OrganizationId, structures, ct);
        return RegulatoryIdentityAccess.Project(v);
    }
}
