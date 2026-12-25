using System.Runtime.InteropServices;

namespace Sim.Mujoco;

/// <summary>
/// Narrow 3.14.0 mjData/mjContact ABI view. It is intentionally version gated by
/// MujocoNative. mjData's first 97 pointers end immediately before contact.
/// </summary>
internal static unsafe class MujocoContacts
{
    private const int SolverStatBytes = 40;
    private const int SolverSlots = 20 * 200;
    private const int WarningStatBytes = 8;
    private const int WarningSlots = 7;
    private const int TimerStatBytes = 16;
    private const int TimerSlots = 15;
    private const int ContactBytes = 584;
    private const int ContactDistOffset = 0;  // mjContact: dist(0)
    private const int ContactPosOffset = 8;   // mjContact: dist(0) → pos[3](8)
    private const int ContactFrameOffset = 32; // mjContact: frame[9](32) = n[0..2], t1[3..5], t2[6..8]
    private const int ContactFrictionOffset = 112; // mjContact: includemargin(104) → friction[5](112)
    private const int ContactSolrefOffset = 152;   // mjContact: friction[5](112..152) → solref[2](152..168)
    private const int ContactGeom0Offset = 540;
    private const int ContactGeom1Offset = 544;
    private const int ContactPointerOrdinal = 98;
    private const int MaxPlausibleContacts = 4096;

    static MujocoContacts()
    {
        // Compiled from the official 3.14.0 Windows x64 headers (abi-probe.c).
        if (sizeof(DataHeader) != 160672
            || Marshal.OffsetOf<DataHeader>(nameof(DataHeader.Ncon)).ToInt64() != 160560
            || sizeof(DataHeader) + (ContactPointerOrdinal - 1) * IntPtr.Size != 161448)
        {
            throw new InvalidOperationException("MuJoCo 3.14.0 contact ABI layout is not compatible with this process.");
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct DataHeader
    {
        public long Narena;
        public long Nbuffer;
        public int Nplugin;
        public nuint Pstack;
        public nuint Pbase;
        public nuint Parena;
        public nuint Threadpool;
        public byte Threadlock;
        public long MaxuseStack;
        public long MaxuseArena;
        public int MaxuseCon;
        public int MaxuseEfc;
        public fixed byte Solver[SolverStatBytes * SolverSlots];
        public fixed int SolverNiter[20];
        public fixed int SolverNnz[20];
        public fixed double SolverFwdinv[2];
        public fixed byte Warning[WarningStatBytes * WarningSlots];
        public fixed byte Timer[TimerStatBytes * TimerSlots];
        public int Ncon;
        public int Ne;
        public int Nf;
        public int Nl;
        public int Nefc;
        public int Nj;
        public int EfmActive;
        public int NefmK;
        public int Nefmcon;
        public int NefmT;
        public int NefmA;
        public int Nefmdof;
        public int NefmL;
        public int Ny;
        public int Na;
        public int Nisland;
        public int Nidof;
        public int NtreeAwake;
        public int NbodyAwake;
        public int NparentAwake;
        public int NvAwake;
        public byte FlgEnergypos;
        public byte FlgEnergyvel;
        public byte FlgSubtreevel;
        public byte FlgRnepost;
        public double Time;
        public fixed double Energy[2];
    }

    /// <summary>单条 mjContact 完整快照（ABI 自校验与接触诊断用）。</summary>
    internal readonly record struct ContactSnapshot(
        int Geom0, int Geom1, double Dist,
        double Px, double Py, double Pz,
        double Nx, double Ny, double Nz,
        double T1x, double T1y, double T1z,
        double T2x, double T2y, double T2z,
        double F0, double F1, double F2,
        double Solref0 = 0, double Solref1 = 0);

    /// <summary>读取当前 mjData arena 总容量与峰值使用量（验证重复重建约束不泄漏 arena）。</summary>
    internal static (long Narena, long MaxuseArena) ReadArenaUsage(IntPtr data)
    {
        var header = (DataHeader*)data;
        return (header->Narena, header->MaxuseArena);
    }

    /// <summary>读取当前 mjData 峰值接触数与峰值约束行总数（压力场景验证不触及 nconmax/njmax）。</summary>
    internal static (int MaxuseCon, int MaxuseEfc) ReadContactPeakUsage(IntPtr data)
    {
        var header = (DataHeader*)data;
        return (header->MaxuseCon, header->MaxuseEfc);
    }

    /// <summary>读取当前所有活动接触的完整几何/帧/摩擦字段。</summary>
    internal static List<ContactSnapshot> ReadContacts(IntPtr data)
    {
        var header = (DataHeader*)data;
        var ncon = header->Ncon;
        if (ncon < 0 || ncon > MaxPlausibleContacts)
        {
            throw new InvalidOperationException($"Invalid MuJoCo contact count {ncon}; native ABI may be incompatible.");
        }
        var result = new List<ContactSnapshot>(ncon);
        if (ncon == 0) return result;
        var contacts = ContactArray(data);
        for (var i = 0; i < ncon; i++)
        {
            var c = contacts + i * ContactBytes;
            var pos = (double*)(c + ContactPosOffset);
            var frame = (double*)(c + ContactFrameOffset);
            var friction = (double*)(c + ContactFrictionOffset);
            var solref = (double*)(c + ContactSolrefOffset);
            result.Add(new ContactSnapshot(
                *(int*)(c + ContactGeom0Offset), *(int*)(c + ContactGeom1Offset),
                *(double*)(c + ContactDistOffset),
                pos[0], pos[1], pos[2],
                frame[0], frame[1], frame[2],
                frame[3], frame[4], frame[5],
                frame[6], frame[7], frame[8],
                friction[0], friction[1], friction[2],
                solref[0], solref[1]));
        }
        return result;
    }

    /// <summary>
    /// 将“车轮 geom × 可行驶场地 geom”接触的切向帧实时对齐到车体滚动方向 (t1) 与轮轴侧向 (t2)，
    /// 并写入各向异性滑动摩擦 (longFriction, latFriction)，实现航向不变的滑移转向动力学。
    /// 返回本子步被改写的接触条数。
    /// </summary>
    internal static int AlignAnisotropicWheelContacts(
        IntPtr data,
        HashSet<int> usWheels,
        HashSet<int> themWheels,
        HashSet<int> drivableGeoms,
        double usFwdX, double usFwdY, double usFwdZ,
        double themFwdX, double themFwdY, double themFwdZ,
        double longFriction, double latFriction)
    {
        var header = (DataHeader*)data;
        var ncon = header->Ncon;
        if (ncon < 0 || ncon > MaxPlausibleContacts)
        {
            throw new InvalidOperationException($"Invalid MuJoCo contact count {ncon}; native ABI may be incompatible.");
        }
        if (ncon == 0) return 0;
        var contacts = ContactArray(data);
        var modified = 0;
        for (var i = 0; i < ncon; i++)
        {
            var c = contacts + i * ContactBytes;
            var g0 = *(int*)(c + ContactGeom0Offset);
            var g1 = *(int*)(c + ContactGeom1Offset);

            double fx, fy, fz;
            if ((usWheels.Contains(g0) && drivableGeoms.Contains(g1))
                || (usWheels.Contains(g1) && drivableGeoms.Contains(g0)))
            {
                fx = usFwdX; fy = usFwdY; fz = usFwdZ;
            }
            else if ((themWheels.Contains(g0) && drivableGeoms.Contains(g1))
                || (themWheels.Contains(g1) && drivableGeoms.Contains(g0)))
            {
                fx = themFwdX; fy = themFwdY; fz = themFwdZ;
            }
            else
            {
                continue;
            }

            var frame = (double*)(c + ContactFrameOffset);
            var nx = frame[0];
            var ny = frame[1];
            var nz = frame[2];
            var dot = fx * nx + fy * ny + fz * nz;
            var t1x = fx - dot * nx;
            var t1y = fy - dot * ny;
            var t1z = fz - dot * nz;
            var t1Len = Math.Sqrt(t1x * t1x + t1y * t1y + t1z * t1z);
            if (t1Len < 1e-6)
            {
                continue; // 极端竖直朝向退化，保持原接触帧避免 NaN
            }
            t1x /= t1Len;
            t1y /= t1Len;
            t1z /= t1Len;

            var t2x = ny * t1z - nz * t1y;
            var t2y = nz * t1x - nx * t1z;
            var t2z = nx * t1y - ny * t1x;
            var t2Len = Math.Sqrt(t2x * t2x + t2y * t2y + t2z * t2z);
            if (t2Len < 1e-6)
            {
                continue;
            }
            t2x /= t2Len;
            t2y /= t2Len;
            t2z /= t2Len;

            frame[3] = t1x;
            frame[4] = t1y;
            frame[5] = t1z;
            frame[6] = t2x;
            frame[7] = t2y;
            frame[8] = t2z;

            var friction = (double*)(c + ContactFrictionOffset);
            friction[0] = longFriction;
            friction[1] = latFriction;
            modified++;
        }
        return modified;
    }

    /// <summary>
    /// 运行时调优跨车接触（us ↔ them）摩擦上限与过阻尼 solref，避免外露车轮滑入
    /// 多凸块车身接缝时出现高摩擦爬墙夹挤与 EPA 法向反转弹射。不影响轮-地、轮-围栏与块接触。
    /// 返回本子步被改写的接触条数。
    /// </summary>
    internal static int TuneRobotPairContacts(
        IntPtr data,
        HashSet<int> usGeoms,
        HashSet<int> themGeoms,
        HashSet<int> usWheels,
        HashSet<int> themWheels,
        double wheelSlide,
        double wheelSolrefTimeconst,
        double wheelSolrefDampRatio,
        double bodyMaxSlide,
        double bodySolrefTimeconst,
        double bodySolrefDampRatio)
    {
        var header = (DataHeader*)data;
        var ncon = header->Ncon;
        if (ncon < 0 || ncon > MaxPlausibleContacts)
        {
            throw new InvalidOperationException($"Invalid MuJoCo contact count {ncon}; native ABI may be incompatible.");
        }
        if (ncon == 0) return 0;
        var contacts = ContactArray(data);
        var modified = 0;
        for (var i = 0; i < ncon; i++)
        {
            var c = contacts + i * ContactBytes;
            var g0 = *(int*)(c + ContactGeom0Offset);
            var g1 = *(int*)(c + ContactGeom1Offset);
            var isRobotPair = (usGeoms.Contains(g0) && themGeoms.Contains(g1))
                || (usGeoms.Contains(g1) && themGeoms.Contains(g0));
            if (!isRobotPair)
            {
                continue;
            }
            var hasWheel = usWheels.Contains(g0) || usWheels.Contains(g1)
                || themWheels.Contains(g0) || themWheels.Contains(g1);
            var friction = (double*)(c + ContactFrictionOffset);
            var solref = (double*)(c + ContactSolrefOffset);
            if (hasWheel)
            {
                friction[0] = Math.Min(friction[0], wheelSlide);
                friction[1] = Math.Min(friction[1], wheelSlide);
                solref[0] = Math.Max(solref[0], wheelSolrefTimeconst);
                solref[1] = Math.Max(solref[1], wheelSolrefDampRatio);
                modified++;
            }
            else
            {
                friction[0] = Math.Min(friction[0], bodyMaxSlide);
                friction[1] = Math.Min(friction[1], bodyMaxSlide);
                solref[0] = Math.Max(solref[0], bodySolrefTimeconst);
                solref[1] = Math.Max(solref[1], bodySolrefDampRatio);
                modified++;
            }
        }
        return modified;
    }

    private static byte* ContactArray(IntPtr data)
    {
        var contactAddress = (byte*)data + sizeof(DataHeader) + (ContactPointerOrdinal - 1) * IntPtr.Size;
        var contacts = *(byte**)contactAddress;
        if (contacts == null)
        {
            throw new InvalidOperationException("MuJoCo reported contacts but its contact array is null.");
        }
        return contacts;
    }

    /// <summary>带接触点世界坐标的访问(标定轮诊断用): (geom0, geom1, posX, posY, posZ)。</summary>
    internal static void VisitWithPos(IntPtr data, Action<int, int, double, double, double> callback)
    {
        var header = (DataHeader*)data;
        var ncon = header->Ncon;
        if (ncon < 0 || ncon > MaxPlausibleContacts)
        {
            throw new InvalidOperationException($"Invalid MuJoCo contact count {ncon}; native ABI may be incompatible.");
        }
        if (ncon == 0) return;
        var contactAddress = (byte*)data + sizeof(DataHeader) + (ContactPointerOrdinal - 1) * IntPtr.Size;
        var contacts = *(byte**)contactAddress;
        if (contacts == null)
        {
            throw new InvalidOperationException("MuJoCo reported contacts but its contact array is null.");
        }
        for (var i = 0; i < ncon; i++)
        {
            var c = contacts + i * ContactBytes;
            callback(*(int*)(c + ContactGeom0Offset), *(int*)(c + ContactGeom1Offset),
                *(double*)(c + ContactPosOffset), *(double*)(c + ContactPosOffset + 8),
                *(double*)(c + ContactPosOffset + 16));
        }
    }

    internal static void Visit(IntPtr data, Action<int, int> callback)
    {
        var header = (DataHeader*)data;
        var ncon = header->Ncon;
        if (ncon < 0 || ncon > MaxPlausibleContacts)
        {
            throw new InvalidOperationException($"Invalid MuJoCo contact count {ncon}; native ABI may be incompatible.");
        }
        if (ncon == 0) return;
        var contactAddress = (byte*)data + sizeof(DataHeader) + (ContactPointerOrdinal - 1) * IntPtr.Size;
        var contacts = *(byte**)contactAddress;
        if (contacts == null)
        {
            throw new InvalidOperationException("MuJoCo reported contacts but its contact array is null.");
        }
        for (var i = 0; i < ncon; i++)
        {
            var c = contacts + i * ContactBytes;
            callback(*(int*)(c + ContactGeom0Offset), *(int*)(c + ContactGeom1Offset));
        }
    }
}
