namespace ConexyAI.Configuration;

/// <summary>Revision of the separate 18+ registration attestation. Not an age verification.</summary>
public static class RegistrationAge
{
    // Bump with the registration terms and the frontend's REGISTRATION_TERMS_VERSION.
    public const string CurrentVersion = "2026-12-18";

    public const string AttestationRu = "Подтверждаю, что мне исполнилось 18 лет";
    public const string AttestationEn = "I confirm that I am at least 18 years old";
}
