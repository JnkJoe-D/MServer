namespace MServer.Online;

internal readonly record struct CharacterProgression(int Level, int Experience)
{
    private const int ExperiencePerTraining = 100;
    private const int ExperiencePerLevel = 100;

    public CharacterProgression Train()
    {
        int experience = checked(Experience + ExperiencePerTraining);
        int levelsGained = experience / ExperiencePerLevel - Experience / ExperiencePerLevel;
        return new CharacterProgression(checked(Level + levelsGained), experience);
    }
}
