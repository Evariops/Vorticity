namespace Vorticity.Execution;

/// <summary>
/// What a question's work spreads over: the session's lanes, which its helpers compute on, and the question's degree, the
/// lanes it takes of them at most, its caller's included.
/// </summary>
/// <param name="Lanes">The session's lanes.</param>
/// <param name="Degree">The lanes at most, the caller's included.</param>
internal readonly record struct Spread(LaneBudget Lanes, int Degree);
