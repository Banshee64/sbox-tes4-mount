// Ported from SpeedTreeRT (IDV) as reconstructed in tes4decomp-public; see THIRD_PARTY.md
using System.Collections.Generic;

namespace Oblivion.Formats.SpeedTree;

/// <summary>
/// CLeafLodEngine: builds the next, sparser leaf LOD by pairing each leaf with its nearest unpaired neighbour (within the
/// spacing tolerance) and merging a random share of the pairs into one leaf at their midpoint, nudged for the larger size.
/// </summary>
internal sealed class LeafLodEngine
{
	readonly List<SptLeafTexture> _textures;
	readonly float _spacingTolerance;
	readonly float _reductionPercentage;
	readonly float _sizeIncreaseFactor;
	readonly List<(BillboardLeaf Leaf, BillboardLeaf Match)> _pairs = new();

	public LeafLodEngine( List<SptLeafTexture> textures, float spacingTolerance, float reductionPercentage, float sizeIncreaseFactor )
	{
		_textures = textures;
		_spacingTolerance = spacingTolerance;
		_reductionPercentage = reductionPercentage;
		_sizeIncreaseFactor = sizeIncreaseFactor;
	}

	public List<BillboardLeaf> ComputeNextLevel( List<BillboardLeaf> original, IdvRandom random )
	{
		FindPairs( original );
		return BuildNewLeaves( random );
	}

	List<BillboardLeaf> BuildNewLeaves( IdvRandom random )
	{
		var leaves = new List<BillboardLeaf>();
		foreach ( var (leaf, match) in _pairs )
		{
			// randomly drop the reduction percentage of the pairs
			if ( random.GetUniform( 0.0f, 1.0f ) > _reductionPercentage )
			{
				var merged = leaf.Clone();
				var position = (leaf.Position + match.Position) * 0.5f;
				var texture = _textures[leaf.LeafTexture];
				float adjust = (texture.Origin.Y - 0.5f) * (_sizeIncreaseFactor * texture.SizeUsed.Y * 0.5f);
				position.Z += adjust;
				merged.Position = position;
				merged.SetColor( (leaf.GetColor() + match.GetColor()) * 0.5f, false );
				leaves.Add( merged );
			}
		}
		return leaves;
	}

	/// <summary>
	/// FindPairs, quirks included: a leaf already taken as someone's match can still pick its own match, and the search for a
	/// leaf's match stops at the first already-paired leaf after it.
	/// </summary>
	void FindPairs( List<BillboardLeaf> original )
	{
		var found = new bool[original.Count + 1];
		for ( int i = 0; i < original.Count; ++i )
		{
			var leaf = original[i];
			BillboardLeaf match = null;
			float shortestDistance = float.MaxValue;
			int pairedIndex = -1;
			int searchIndex = i + 1;
			for ( int j = i + 1; j < original.Count && !found[searchIndex]; ++j )
			{
				if ( !found[searchIndex] )
				{
					float distance = leaf.Position.Distance( original[j].Position );
					if ( distance < _spacingTolerance && distance < shortestDistance )
					{
						shortestDistance = distance;
						match = original[j];
						pairedIndex = searchIndex;
					}
				}
				searchIndex++;
			}
			if ( match is not null )
			{
				found[pairedIndex] = true;
				_pairs.Add( (leaf, match) );
			}
		}
	}
}
