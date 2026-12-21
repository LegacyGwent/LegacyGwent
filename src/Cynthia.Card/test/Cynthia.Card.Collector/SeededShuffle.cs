using System;
using System.Collections.Generic;

namespace Cynthia.Card.AI
{
    // Compiled only in the standalone evaluation build. Native AI code uses unqualified
    // .Mess() for its random choices. Bind that extension to the existing seeded shuffle
    // in the enclosing namespace. No strategy code or engine RNG is replaced.
    public static class SeededShuffle
    {
        [ThreadStatic] private static Random _current;

        public static int Choose(Random rng, Func<int> choose)
        {
            var previous = _current;
            _current = rng;
            try { return choose(); }
            finally { _current = previous; }
        }

        public static IEnumerable<T> Mess<T>(this IEnumerable<T> items)
        {
            if (_current == null) throw new InvalidOperationException("Missing offline rule-seat RNG.");
            return Cynthia.Card.EnumerableExtensions.Mess(items, _current);
        }
    }
}
