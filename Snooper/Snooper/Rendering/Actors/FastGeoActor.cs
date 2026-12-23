using CUE4Parse.UE4.Assets.Exports.FastGeoStreaming;
using CUE4Parse.UE4.Assets.Exports.StaticMesh;
using Serilog;
using Snooper.Rendering.Components.Mesh;
using Snooper.Rendering.Components.Transforms;

namespace Snooper.Rendering.Actors;

/// <summary>
/// WuWa fork: the static mesh components of one FastGeoContainer (a level's AssetUserData),
/// as one node in the hierarchy: its clusters and HLODs, each component at its WorldTransform with its OverrideMaterials.
/// Other FastGeo arrays (instanced, skinned, decals) are not drawn; WuWa writes none.
/// </summary>
public class FastGeoActor : Actor
{
    public int Drawn { get; }
    public int Skipped { get; }

    public FastGeoActor(UFastGeoContainer container) : base(container)
    {
        var root = new SpatialComponent(null, "FastGeoRoot");
        Components.Add(root);

        var clusters = (container.ComponentClusters ?? []).Concat(container.HLODs ?? Array.Empty<FFastGeoComponentCluster>());
        foreach (var cluster in clusters)
        {
            foreach (var component in cluster.StaticMeshComponents)
            {
                var meshPtr = component.SceneProxyDesc?.StaticMeshSceneProxyDesc?.StaticMesh;
                try
                {
                    if (meshPtr is not { IsNull: false } || !meshPtr.TryLoad<UStaticMesh>(out var mesh))
                    {
                        Skipped++;
                        continue;
                    }

                    var mc = new StaticMeshComponent(mesh, component);
                    if (mc.Descriptor.Lods.Length == 0)
                    {
                        Skipped++;
                        continue;
                    }

                    mc.Relation = root;
                    Components.Add(mc);
                    Drawn++;
                }
                catch (Exception e)
                {
                    Skipped++;
                    Log.Warning(e, "{Container}: FastGeo component {Index} ({Mesh}) could not be added", container.Name, component.ComponentIndex, meshPtr?.Name);
                }
            }
        }

        if (container.FastGeoError != null)
            Log.Warning("{Container} was read only in part: {Error}", container.Name, container.FastGeoError);
    }
}
