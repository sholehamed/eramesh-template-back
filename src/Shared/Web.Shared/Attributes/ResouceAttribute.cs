namespace Web.Shared.Attributes
{
    public class ResouceAttribute(string summary, string description) : Attribute
    {
        public string Summary { get; } = summary;
        public string Description { get; } = description;
    }
}
