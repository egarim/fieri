// T-FIE-20 fixture: two compile errors on purpose. Only the first (CS0103) may reach the step's failureDetail.
public static class PlantedErrors
{
    public static int First() => undefinedName;

    public static int Second() => "not a number";
}
