using DemoAgent.Core.Api.Api;
using FluentValidation;

namespace DemoAgent.Core.Api.Endpoints;

internal sealed class MapRequestValidator : AbstractValidator<MapRequest>
{
    public MapRequestValidator()
    {
        RuleLevelCascadeMode = CascadeMode.Stop;
        RuleFor(r => r.Notes).MaximumLength(2000);
        RuleFor(r => r.Pages).NotNull().Must(p => p.Length <= 500);
        RuleFor(r => r.Features).NotNull().Must(f => f.Length <= 500);
        RuleFor(r => r.Pages).Must(p => p.Where(x => x is not null).Select(x => x.PageKey).Distinct(StringComparer.Ordinal).Count() == p.Length)
            .When(r => r.Pages is not null).WithMessage("page_key values must be unique.");
        RuleForEach(r => r.Pages).NotNull().ChildRules(page =>
        {
            page.RuleLevelCascadeMode = CascadeMode.Stop;
            page.RuleFor(p => p.PageKey).NotEmpty().MaximumLength(120).Matches(Validation.PageKeyPattern);
            page.RuleFor(p => p.UrlPattern).NotEmpty().MaximumLength(500);
            page.RuleFor(p => p.Title).NotEmpty().MaximumLength(200);
            page.RuleFor(p => p.Purpose).NotNull().MaximumLength(2000);
            page.RuleFor(p => p.ReachSteps).Must(e => e is null || Json.IsArray(e.Value)).WithMessage("reach_steps must be an array.");
            page.RuleFor(p => p.KeyElements).Must(e => e is null || Json.IsArray(e.Value)).WithMessage("key_elements must be an array.");
        });
        RuleForEach(r => r.Features).NotNull().ChildRules(feature =>
        {
            feature.RuleLevelCascadeMode = CascadeMode.Stop;
            feature.RuleFor(f => f.Name).NotEmpty().MaximumLength(200);
            feature.RuleFor(f => f.Description).NotNull().MaximumLength(2000);
            feature.RuleFor(f => f.PageKeys).NotEmpty();
            feature.RuleFor(f => f.Priority).InclusiveBetween(1, 5);
        });
    }
}
