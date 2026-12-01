using System.Runtime.Intrinsics.X86;

namespace Vorticity.Arrays.Kernels;

/// <summary>
/// Whether the machine's bit deposit and extract (BMI2's <c>pdep</c> and <c>pext</c>) are fast: a cycle or three, as on
/// Intel's since Haswell and AMD's since Zen 3. AMD's Zen, Zen+ and Zen 2 (family 17h) run them in microcode, tens of
/// cycles each, past the scalar loops they replace; there the kernels take those loops. The other BMI2 instructions, such
/// as <c>bzhi</c>, are fast everywhere and keep their own test.
/// </summary>
internal static class FastBitDeposits
{
    /// <summary>Whether <c>pdep</c> and <c>pext</c> exist on 64-bit words and run fast.</summary>
    internal static readonly bool IsSupported = Bmi2.X64.IsSupported && !Microcoded();

    /// <summary>Whether the processor is AMD's of family 17h.</summary>
    private static bool Microcoded()
    {
        if (!X86Base.IsSupported)
        {
            return false;
        }

        (int _, int ebx, int ecx, int edx) = X86Base.CpuId(0, 0);
        bool amd = ebx == 0x68747541 && edx == 0x69746E65 && ecx == 0x444D4163; // "AuthenticAMD"
        if (!amd)
        {
            return false;
        }

        (int eax, int _, int _, int _) = X86Base.CpuId(1, 0);
        int family = (eax >> 8) & 0xF;
        if (family == 0xF)
        {
            family += (eax >> 20) & 0xFF;
        }

        return family == 0x17;
    }
}
