using Sim.Core;

namespace Sim.Mujoco;

/// <summary>
/// 训练专用 physics factory: 同一场景内容哈希的 mjModel 会话级复用(编译一次),
/// 每集创建独立 backend/mjData。带 LRU 上限以防域随机化(DR)无限累积原生模型导致 OOM。
/// 普通比赛 factory 每场独立编译, 不受影响。
/// 模型句柄由本 factory 持有, 经 ReleaseAll 统一释放。
/// </summary>
public sealed class MujocoTrainingPhysicsBackendFactory : IPhysicsBackendFactory
{
    public const int DefaultMaxCachedModels = 32;

    private readonly int _maxCachedModels;
    private readonly Dictionary<string, (IntPtr Model, LinkedListNode<string> Node)> _models = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _lruOrder = new();

    public MujocoTrainingPhysicsBackendFactory(int maxCachedModels = DefaultMaxCachedModels)
    {
        if (maxCachedModels < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCachedModels), "maxCachedModels must be at least 1.");
        }
        _maxCachedModels = maxCachedModels;
    }

    public int CompileCount { get; private set; }

    public int CachedModelCount => _models.Count;

    public IPhysicsBackend Create(PhysicsBackendContext context)
    {
        // 每集生成一次 MJCF + 哈希: 与生产 factory 同口径解析 DR 轮-地摩擦缩放;
        // 缓存未命中时用同一份 xml/资产 编译, 复用构造直接携带哈希与 wheelContact。
        var wheelContact = MujocoPhysicsBackendFactory.ResolveWheelContact(context);
        var generated = MujocoModel.GenerateDetailed(context, wheelContact: wheelContact);
        var hash = generated.Sha256;
        if (_models.TryGetValue(hash, out var entry))
        {
            _lruOrder.Remove(entry.Node);
            _lruOrder.AddFirst(entry.Node);
            return new MujocoPhysicsBackend(context, entry.Model, generated, wheelContact: wheelContact);
        }

        while (_models.Count >= _maxCachedModels && _lruOrder.Last is { } oldest)
        {
            var oldestHash = oldest.Value;
            _lruOrder.RemoveLast();
            if (_models.Remove(oldestHash, out var evicted))
            {
                MujocoNative.DeleteModel(evicted.Model);
            }
        }

        var model = MujocoNative.CreateModel(generated.Xml, generated.Assets);
        var node = _lruOrder.AddFirst(hash);
        _models[hash] = (model, node);
        CompileCount++;
        return new MujocoPhysicsBackend(context, model, generated, wheelContact: wheelContact);
    }

    public void ReleaseAll()
    {
        foreach (var entry in _models.Values)
        {
            MujocoNative.DeleteModel(entry.Model);
        }
        _models.Clear();
        _lruOrder.Clear();
    }
}
