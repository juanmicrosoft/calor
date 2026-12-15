namespace FluentValidation.Resources;

internal static class LegacyMessageKeys {
	public static string Resolve(string key) => key switch {
		"email_error" => "EmailValidator",
		"greaterthanorequal_error" => "GreaterThanOrEqualValidator",
		"greaterthan_error" => "GreaterThanValidator",
		"length_error" => "LengthValidator",
		"lessthanorequal_error" => "LessThanOrEqualValidator",
		"lessthan_error" => "LessThanValidator",
		"notempty_error" => "NotEmptyValidator",
		"notequal_error" => "NotEqualValidator",
		"notnull_error" => "NotNullValidator",
		"predicate_error" => "PredicateValidator",
		"regex_error" => "RegularExpressionValidator",
		"equal_error" => "EqualValidator",
		"exact_length_error" => "ExactLengthValidator",
		"inclusivebetween_error" => "InclusiveBetweenValidator",
		"exclusivebetween_error" => "ExclusiveBetweenValidator",
		_ => key,
	};
}
