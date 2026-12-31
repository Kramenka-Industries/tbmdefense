namespace TbmDefense;

/// <summary>Where the launch-time impact point is taken from when a TBM is priced.</summary>
internal enum DefenseValuationSource
{
    /// <summary>The attacker's launch aim point (BallisticMissileGuidance.knownPos).</summary>
    LaunchValue,
    /// <summary>The impact point projected from the defender's own track of the missile.</summary>
    DefendersPicture
}
