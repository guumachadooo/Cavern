using System.Collections.Generic;
using System;
using Cavern.Channels;
using Cavern.Format.Common;
using Cavern.Format.Container.MXF;
using Cavern.Format.Decoders;
using Cavern.Format.Exceptions;
using Cavern.Utilities;

namespace Cavern.Format.Consts {
    /// <summary>
    /// Shorthands for integer sample handling.
    /// </summary>
    internal static class BitConversions {
        /// <summary>
        /// Maximum value in a 24-bit integer sample.
        /// </summary>
        public const int int24Max = (1 << 23) - 1;

        /// <summary>
        /// Convert an 8-bit integer sample to float.
        /// </summary>
        public const float fromInt8 = 1f / sbyte.MaxValue;

        /// <summary>
        /// Convert a 16-bit integer sample to float.
        /// </summary>
        public const float fromInt16 = 1f / short.MaxValue;

        /// <summary>
        /// Convert a 24-bit integer sample to float.
        /// </summary>
        public const float fromInt24 = 1f / int24Max;

        /// <summary>
        /// Convert a 32-bit integer sample to float.
        /// </summary>
        public const float fromInt32 = 1f / int.MaxValue;
    }

    /// <summary>
    /// Constants for reading/writing Core Audio Format files.
    /// </summary>
    internal static class CoreAudioFormatConsts {
        /// <summary>
        /// caff sync word, stream marker.
        /// </summary>
        public const int syncWord = 0x66666163;

        /// <summary>
        /// desc sync word, audio description chunk marker.
        /// </summary>
        public const int audioDescriptionChunk = 0x63736564;
    }

    /// <summary>
    /// Constants needed across the entire library.
    /// </summary>
    internal static class FormatConsts {
        /// <summary>
        /// Only read 10 MB blocks at max to optimize I/O performance.
        /// </summary>
        public const int blockSize = 10 * 1024 * 1024;
    }

    /// <summary>
    /// Used for both <see cref="LimitlessAudioFormatReader"/> and <see cref="LimitlessAudioFormatWriter"/>.
    /// </summary>
    internal static class LimitlessAudioFormatConsts {
        /// <summary>
        /// First half of the LIMITLESS word as a single int for quick format detection.
        /// </summary>
        public const int syncWord = 0x494D494C;

        /// <summary>
        /// Limitless Audio Format indicator starting bytes, first 4.
        /// </summary>
        public static readonly byte[] limitless1 = { (byte)'L', (byte)'I', (byte)'M', (byte)'I' };

        /// <summary>
        /// Limitless Audio Format indicator starting bytes, following 5.
        /// </summary>
        public static readonly byte[] limitless2 = { (byte)'T', (byte)'L', (byte)'E', (byte)'S', (byte)'S' };

        /// <summary>
        /// Header marker bytes.
        /// </summary>
        public static readonly byte[] head = { (byte)'H', (byte)'E', (byte)'A', (byte)'D' };
    }

    /// <summary>
    /// Constants used for the MP4 file format.
    /// </summary>
    internal static class MP4Consts {
        /// <summary>
        /// FourCC marker of the file type box (ftyp).
        /// </summary>
        public const uint fileTypeBox = 0x66747970;

        /// <summary>
        /// FourCC marker of the boxes to skip (free).
        /// </summary>
        public const uint freeBox = 0x66726565;

        /// <summary>
        /// FourCC marker of the metadata box (moov).
        /// </summary>
        public const uint metadataBox = 0x6D6F6F76;

        /// <summary>
        /// FourCC marker of the <see cref="metadataBox"/>'s header box (mvhd).
        /// </summary>
        public const uint metadataHeaderBox = 0x6D766864;

        /// <summary>
        /// FourCC marker of the box where raw bytes of the tracks can be found (mdat).
        /// </summary>
        public const uint rawBox = 0x6D646174;

        /// <summary>
        /// FourCC marker of the track metadata box (trak).
        /// </summary>
        public const uint trackBox = 0x7472616B;

        /// <summary>
        /// FourCC marker of the <see cref="trackBox"/>'s header child box (tkhd).
        /// </summary>
        public const uint trackHeaderBox = 0x746B6864;

        /// <summary>
        /// FourCC marker of the edits box (edts).
        /// </summary>
        public const uint editsBox = 0x65647473;

        /// <summary>
        /// FourCC marker of <see cref="editsBox"/>'s edit list child box (elst).
        /// </summary>
        public const uint editListBox = 0x656C7374;

        /// <summary>
        /// FourCC marker of the <see cref="trackBox"/>'s media child box (mdia).
        /// </summary>
        public const uint mediaBox = 0x6D646961;

        /// <summary>
        /// FourCC marker of the <see cref="mediaBox"/>'s media header box (mdhd).
        /// </summary>
        public const uint mediaHeaderBox = 0x6D646864;

        /// <summary>
        /// FourCC marker of the <see cref="mediaBox"/>'s media information box (minf).
        /// </summary>
        public const uint mediaInfoBox = 0x6D696E66;

        /// <summary>
        /// FourCC marker of the <see cref="mediaInfoBox"/>'s sample table box (stbl).
        /// </summary>
        public const uint sampleTableBox = 0x7374626C;

        /// <summary>
        /// FourCC marker of the <see cref="sampleTableBox"/>'s sample description box (stsd).
        /// </summary>
        public const uint sampleDescriptionBox = 0x73747364;

        /// <summary>
        /// FourCC marker of the <see cref="sampleTableBox"/>'s sample durations for media samples (stts).
        /// </summary>
        public const uint timeToSampleBox = 0x73747473;

        /// <summary>
        /// FourCC marker of the <see cref="sampleTableBox"/>'s chunk assignment (stsc).
        /// </summary>
        public const uint sampleToChunkBox = 0x73747363;

        /// <summary>
        /// FourCC marker of the <see cref="sampleTableBox"/>'s sample size list (stsz).
        /// </summary>
        public const uint sampleSizeBox = 0x7374737A;

        /// <summary>
        /// FourCC marker of the <see cref="sampleTableBox"/>'s 32-bit chunk size list (stco).
        /// </summary>
        public const uint chunkOffset32 = 0x7374636F;

        /// <summary>
        /// FourCC marker of the <see cref="sampleTableBox"/>'s 64-bit chunk size list (co64).
        /// </summary>
        public const uint chunkOffset64 = 0x636F3634;

        /// <summary>
        /// The FourCC markers of <see cref="Codec"/>s for <see cref="sampleDescriptionBox"/>es.
        /// </summary>
        public static readonly Dictionary<uint, Codec> trackCodecs = new Dictionary<uint, Codec> {
            [0x64766831] = Codec.HEVC_DolbyVision, // dvh1
            [0x64766865] = Codec.HEVC_DolbyVision, // dvhe
            [0x68657631] = Codec.HEVC, // hev1
            [0x68766331] = Codec.HEVC, // hvc1
            [0x61766331] = Codec.AVC, // avc1
            [0x65632D33] = Codec.EnhancedAC3, // ec-3
            [0x666C3332] = Codec.PCM_Float, // fl32
            [0x696E3234] = Codec.PCM_LE, // in24
            [0x6970636D] = Codec.PCM_LE, // ipcm
            [0x6C70636D] = Codec.PCM_LE, // lpcm
            [0x736F7774] = Codec.PCM_LE, // sowt
            [0x6D6C7061] = Codec.TrueHD, // mlpa
            [0x64747368] = Codec.DTS_HD, // dtsh
            [0x6474736C] = Codec.DTS_HD, // dtsl
            [0x664C6143] = Codec.FLAC, // fLaC
            [0x4F707573] = Codec.Opus, // Opus
            [0x64747363] = Codec.DTS, // dtsc
            [0x61632D33] = Codec.AC3, // ac-3
        };
    }

    /// <summary>
    /// Constant values used for Material eXchange Format.
    /// </summary>
    internal static class MXFConsts {
        /// <summary>
        /// The first 4 bytes of every MXF <see cref="KeyLengthValueSMPTE"/>. Also the magic number for an MXF file.
        /// </summary>
        public const int universalLabel = 0x342B0E06;

        /// <summary>
        /// The first 4 bytes of every MXF <see cref="KeyLengthValueSMPTE"/> as it's stored in the memory.
        /// </summary>
        public const int universalLabelLE = 0x060E2B34;

        /// <summary>
        /// Registry header of value dictionaries.
        /// </summary>
        public const int packRegistry = 0x02050101;

        /// <summary>
        /// Registry header of immersive audio elements.
        /// </summary>
        public const int immersiveAudioRegistry = 0x01020105;

        /// <summary>
        /// Marks an immersive audio essence block.
        /// </summary>
        public const ulong immersiveAudioEssence = 0x0E09060100000001;
    }

    /// <summary>
    /// Used for both <see cref="MeridianLosslessPackingDecoder"/>.
    /// </summary>
    internal static class MeridianLosslessPackingConsts {
        /// <summary>
        /// Magic number marking a major sync block in an MLP stream.
        /// </summary>
        public const int syncWord = unchecked((int)0xF8726FBA);

        /// <summary>
        /// Bytes that must be read before determining the frame size.
        /// </summary>
        public const int mustDecode = 8;

        /// <summary>
        /// Additional integrity check for major sync blocks.
        /// </summary>
        public const ushort majorSyncSignature = 0xB752;
    }

    /// <summary>
    /// Used for both <see cref="RIFFWaveReader"/> and <see cref="RIFFWaveWriter"/>.
    /// </summary>
    internal static class RIFFWaveConsts {
        /// <summary>
        /// Bit masks for channels present in a WAV file.
        /// </summary>
        [Flags]
        public enum WaveExtensibleChannel {
            /// <summary>
            /// Marks a channel that can't be part of a channel mask.
            /// </summary>
            None,
            FrontLeft = 0x1,
            FrontRight = 0x2,
            FrontCenter = 0x4,
            LowFrequencyEffects = 0x8,
            BackLeft = 0x10,
            BackRight = 0x20,
            FrontLeftCenter = 0x40,
            FrontRightCenter = 0x80,
            BackCenter = 0x100,
            SideLeft = 0x200,
            SideRight = 0x400,
            GodsVoice = 0x800,
            TopFrontLeft = 0x1000,
            TopFrontCenter = 0x2000,
            TopFrontRight = 0x4000,
            TopBackLeft = 0x8000,
            TopBackCenter = 0x10000,
            TopBackRight = 0x20000,
            /// <summary>
            /// A channel that's not even valid as a <see cref="ReferenceChannel"/>.
            /// </summary>
            Unknown = 0x40000
        }

        /// <summary>
        /// Assigns an array of <see cref="ReferenceChannel"/>s to a channel mask while checking for consistency.
        /// </summary>
        /// <remarks>Using an unknown channel results in skipping the channel mapping on export.</remarks>
        public static int CreateChannelMask(ReferenceChannel[] channels) {
            int result = 0;
            List<ReferenceChannel> illegalChannels = null;
            for (int i = 0; i < channels.Length; i++) {
                int mapped = (int)extensibleChannelMapping[(int)channels[i]];
                if (mapped == (int)WaveExtensibleChannel.None) {
                    illegalChannels ??= new List<ReferenceChannel>();
                    illegalChannels.Add(channels[i]);
                } else if (mapped == (int)WaveExtensibleChannel.Unknown) {
                    return -1;
                }
                if ((result & mapped) != 0) {
                    throw new DuplicateChannelException();
                }
                result |= mapped;
            }

            if (illegalChannels != null) {
                throw new InvalidExportChannelException(false, illegalChannels.ToArray());
            }

            for (int i = 1; i < channels.Length; i++) {
                if (extensibleChannelMapping[(int)channels[i - 1]] > extensibleChannelMapping[(int)channels[i]]) {
                    throw new InvalidChannelOrderException();
                }
            }

            return result;
        }

        /// <summary>
        /// Gets which channels and in what order are part of a WAVE file by channel mask.
        /// </summary>
        public static ReferenceChannel[] ParseChannelMask(int mask) {
            ReferenceChannel[] result = new ReferenceChannel[QMath.PopulationCount(mask)];
            Array supportedChannels = Enum.GetValues(typeof(WaveExtensibleChannel));
            int channel = 0;
            for (int ch = 0; ch < supportedChannels.Length; ch++) {
                WaveExtensibleChannel checkedChannel = (WaveExtensibleChannel)supportedChannels.GetValue(ch);
                if ((mask & (int)checkedChannel) != 0) {
                    for (int j = 0; j < extensibleChannelMapping.Length; j++) {
                        if (extensibleChannelMapping[j] == checkedChannel) {
                            result[channel++] = (ReferenceChannel)j;
                            break;
                        }
                    }
                }
            }
            return result;
        }

        /// <summary>
        /// RIFF sync word, stream marker.
        /// </summary>
        public const int syncWord1 = 0x46464952;

        /// <summary>
        /// RF64 sync word, 64-bit stream marker.
        /// </summary>
        public const int syncWord1_64 = 0x34364652;

        /// <summary>
        /// WAVE sync word, specific header section marker.
        /// </summary>
        public const int syncWord2 = 0x45564157;

        /// <summary>
        /// fmt sync word, standard header marker.
        /// </summary>
        public const int formatSync = 0x20746D66;

        /// <summary>
        /// JUNK sync word, ADM BWF header marker.
        /// </summary>
        public const int junkSync = 0x4B4E554A;

        /// <summary>
        /// ds64 sync word, contains 64-bit lengths.
        /// </summary>
        public const int ds64Sync = 0x34367364;

        /// <summary>
        /// axml sync word, ADM XML metadata marker.
        /// </summary>
        public const int axmlSync = 0x6C6D7861;

        /// <summary>
        /// chna sync word, channel assignment to the AXML.
        /// </summary>
        public const int chnaSync = 0x616E6863;

        /// <summary>
        /// Data header marker.
        /// </summary>
        public const int dataSync = 0x61746164;

        /// <summary>
        /// Dolby audio Metadata chunk marker.
        /// </summary>
        public const int dbmdSync = 0x646d6264;

        /// <summary>
        /// Standard WAVEFORMATEXTENSIBLE PCM/IEEE_FLOAT SubFormat GUID trailing 14 bytes.
        /// </summary>
        public static readonly byte[] standardSubFormatGuidTail = { 0, 0, 0, 0, 16, 0, 128, 0, 0, 170, 0, 56, 155, 113 };

        /// <summary>
        /// Ambisonics B-Format (AMB / ambiX) WAVEFORMATEXTENSIBLE SubFormat GUID trailing 14 bytes:
        /// <c>{00000001-0721-11d3-8644-c8c1ca000000}</c> (PCM) / <c>{00000003-0721-11d3-8644-c8c1ca000000}</c> (IEEE Float).
        /// </summary>
        public static readonly byte[] ambisonicSubFormatGuidTail = { 0x00, 0x00, 0x21, 0x07, 0xD3, 0x11, 0x86, 0x44, 0xC8, 0xC1, 0xCA, 0x00, 0x00, 0x00 };

        /// <summary>
        /// Checks whether a 14-byte WAVEFORMATEXTENSIBLE SubFormat GUID tail matches the Ambisonic B-Format GUID.
        /// </summary>
        public static bool IsAmbisonicSubFormatGuidTail(byte[] tail14) {
            if (tail14 == null || tail14.Length < ambisonicSubFormatGuidTail.Length) {
                return false;
            }
            for (int i = 0; i < ambisonicSubFormatGuidTail.Length; i++) {
                if (tail14[i] != ambisonicSubFormatGuidTail[i]) {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Returns the exact Ambisonic spherical harmonic order N if <paramref name="channelCount"/> equals <c>(N + 1)^2</c>
        /// for orders 1..5 (4, 9, 16, 25, 36 channels), otherwise 0.
        /// </summary>
        public static int GetHoaOrderForChannelCount(int channelCount) {
            for (int order = 1; order <= 5; order++) {
                int expected = (order + 1) * (order + 1);
                if (channelCount == expected) {
                    return order;
                }
            }
            return 0;
        }

        /// <summary>
        /// Converts the <see cref="ReferenceChannel"/> values to a <see cref="WaveExtensibleChannel"/>.
        /// </summary>
        public static readonly WaveExtensibleChannel[] extensibleChannelMapping = {
            WaveExtensibleChannel.FrontLeft,
            WaveExtensibleChannel.FrontRight,
            WaveExtensibleChannel.FrontCenter,
            WaveExtensibleChannel.LowFrequencyEffects,
            WaveExtensibleChannel.BackLeft,
            WaveExtensibleChannel.BackRight,
            WaveExtensibleChannel.SideLeft,
            WaveExtensibleChannel.SideRight,
            WaveExtensibleChannel.FrontLeftCenter,
            WaveExtensibleChannel.FrontRightCenter,
            WaveExtensibleChannel.None,
            WaveExtensibleChannel.None,
            WaveExtensibleChannel.Unknown,
            WaveExtensibleChannel.None,
            WaveExtensibleChannel.None,
            WaveExtensibleChannel.TopFrontLeft,
            WaveExtensibleChannel.TopFrontRight,
            WaveExtensibleChannel.None,
            WaveExtensibleChannel.None,
            WaveExtensibleChannel.None,
            WaveExtensibleChannel.None,
            WaveExtensibleChannel.TopFrontCenter,
            WaveExtensibleChannel.GodsVoice,
            WaveExtensibleChannel.BackCenter,
            WaveExtensibleChannel.None,
            WaveExtensibleChannel.None,
            WaveExtensibleChannel.TopBackLeft,
            WaveExtensibleChannel.TopBackRight,
            WaveExtensibleChannel.TopBackCenter
        };
    }
}
