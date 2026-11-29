namespace Borealis.Gpu.Metal;

/// <summary>
/// Borealis.Gpu's formats and enums as Metal's, a <c>switch</c> per enum as <c>Format.ToVk</c> is for Vulkan's. Values come from
/// the groups in Mtl.cs (the SDK's headers).
/// </summary>
internal static class MtlFormats
{
	/// <summary>
	/// A format's <c>MTLPixelFormat</c>; <see cref="MTLPixelFormat.Invalid"/> for one Metal has no texture format for
	/// (<c>RGB32Float</c>). <c>D24UnormS8Uint</c> is made as <c>Depth32FloatStencil8</c>: Apple GPUs have no 24-bit depth.
	/// </summary>
	public static nint Pixel( Format format ) => format switch
	{
		Format.R8Unorm => MTLPixelFormat.R8Unorm,
		Format.RG8Unorm => MTLPixelFormat.RG8Unorm,
		Format.RGBA8Unorm => MTLPixelFormat.RGBA8Unorm,
		Format.RGBA8Srgb => MTLPixelFormat.RGBA8UnormSrgb,
		Format.BGRA8Unorm => MTLPixelFormat.BGRA8Unorm,
		Format.BGRA8Srgb => MTLPixelFormat.BGRA8UnormSrgb,
		Format.RGBA8Snorm => MTLPixelFormat.RGBA8Snorm,
		Format.RGBA8Uint => MTLPixelFormat.RGBA8Uint,
		Format.RGB10A2Unorm => MTLPixelFormat.RGB10A2Unorm,
		Format.BGR10A2Unorm => MTLPixelFormat.BGR10A2Unorm,
		Format.R16Unorm => MTLPixelFormat.R16Unorm,
		Format.R16Uint => MTLPixelFormat.R16Uint,
		Format.R16Float => MTLPixelFormat.R16Float,
		Format.RG16Unorm => MTLPixelFormat.RG16Unorm,
		Format.RG16Float => MTLPixelFormat.RG16Float,
		Format.RGBA16Unorm => MTLPixelFormat.RGBA16Unorm,
		Format.RGBA16Uint => MTLPixelFormat.RGBA16Uint,
		Format.RGBA16Float => MTLPixelFormat.RGBA16Float,
		Format.R32Uint => MTLPixelFormat.R32Uint,
		Format.R32Sint => MTLPixelFormat.R32Sint,
		Format.R32Float => MTLPixelFormat.R32Float,
		Format.RG32Uint => MTLPixelFormat.RG32Uint,
		Format.RG32Float => MTLPixelFormat.RG32Float,
		Format.RGBA32Uint => MTLPixelFormat.RGBA32Uint,
		Format.RGBA32Float => MTLPixelFormat.RGBA32Float,
		Format.RG11B10Float => MTLPixelFormat.RG11B10Float,
		Format.D16Unorm => MTLPixelFormat.Depth16Unorm,
		Format.D32Float => MTLPixelFormat.Depth32Float,
		Format.D24UnormS8Uint => MTLPixelFormat.Depth32FloatStencil8,
		Format.D32FloatS8Uint => MTLPixelFormat.Depth32FloatStencil8,
		Format.BC1Unorm => MTLPixelFormat.BC1RGBA,
		Format.BC1Srgb => MTLPixelFormat.BC1RGBASrgb,
		Format.BC3Unorm => MTLPixelFormat.BC3RGBA,
		Format.BC3Srgb => MTLPixelFormat.BC3RGBASrgb,
		Format.BC4Unorm => MTLPixelFormat.BC4RUnorm,
		Format.BC5Unorm => MTLPixelFormat.BC5RGUnorm,
		Format.BC6HUfloat => MTLPixelFormat.BC6HRGBUfloat,
		Format.BC7Unorm => MTLPixelFormat.BC7RGBAUnorm,
		Format.BC7Srgb => MTLPixelFormat.BC7RGBAUnormSrgb,
		_ => MTLPixelFormat.Invalid,
	};

	/// <summary>Whether a format can be sampled, filtered, rendered to or written as a storage texture on Apple silicon.</summary>
	public static bool Supports( Format format, TextureUsage usage, bool compressionBC )
	{
		if ( Pixel( format ) == MTLPixelFormat.Invalid ) return false;
		if ( format.IsCompressed() ) return compressionBC && (usage & ~(TextureUsage.Sampled | TextureUsage.CopySource | TextureUsage.CopyDestination)) == 0;
		if ( (usage & TextureUsage.DepthTarget) != 0 && !format.IsDepth() ) return false;
		if ( (usage & TextureUsage.ColorTarget) != 0 && format.IsDepth() ) return false;
		if ( (usage & TextureUsage.Storage) != 0 )
		{
			// sRGB and packed formats can't be written by shaders
			if ( format.IsDepth() || format is Format.RGBA8Srgb or Format.BGRA8Srgb or Format.BGRA8Unorm or Format.BGR10A2Unorm or Format.RG11B10Float ) return false;
		}

		return true;
	}

	/// <summary>A vertex attribute format's <c>MTLVertexFormat</c>.</summary>
	public static nint Vertex( VertexFormat format ) => format switch
	{
		VertexFormat.Float => MTLVertex.Float,
		VertexFormat.Float2 => MTLVertex.Float2,
		VertexFormat.Float3 => MTLVertex.Float3,
		VertexFormat.Float4 => MTLVertex.Float4,
		VertexFormat.Half2 => MTLVertex.Half2,
		VertexFormat.Half4 => MTLVertex.Half4,
		VertexFormat.UByte4Norm => MTLVertex.UChar4Normalized,
		VertexFormat.Byte4Norm => MTLVertex.Char4Normalized,
		VertexFormat.UByte4 => MTLVertex.UChar4,
		VertexFormat.UInt => MTLVertex.UInt,
		VertexFormat.UInt2 => MTLVertex.UInt2,
		VertexFormat.UInt3 => MTLVertex.UInt3,
		VertexFormat.UInt4 => MTLVertex.UInt4,
		VertexFormat.UInt1010102Norm => MTLVertex.UInt1010102Normalized,
		VertexFormat.UShort2Norm => MTLVertex.UShort2Normalized,
		VertexFormat.Int => MTLVertex.Int,
		VertexFormat.UByte => MTLVertex.UChar,
		VertexFormat.Byte => MTLVertex.Char,
		_ => MTLVertex.Invalid,
	};

	/// <summary>An index format's <c>MTLIndexType</c>.</summary>
	public static nint Index( IndexFormat format ) => format == IndexFormat.UInt16 ? MTLIndexType.UInt16 : MTLIndexType.UInt32;

	/// <summary>A topology's <c>MTLPrimitiveType</c>.</summary>
	public static nint Primitive( PrimitiveTopology topology ) => topology switch
	{
		PrimitiveTopology.PointList => MTLPrimitiveType.Point,
		PrimitiveTopology.LineList => MTLPrimitiveType.Line,
		PrimitiveTopology.LineStrip => MTLPrimitiveType.LineStrip,
		PrimitiveTopology.TriangleStrip => MTLPrimitiveType.TriangleStrip,
		_ => MTLPrimitiveType.Triangle,
	};

	/// <summary>The topology class a render pipeline is made for.</summary>
	public static nint TopologyClass( PrimitiveTopology topology ) => topology switch
	{
		PrimitiveTopology.PointList => MTLBlend.TopologyPoint,
		PrimitiveTopology.LineList or PrimitiveTopology.LineStrip => MTLBlend.TopologyLine,
		_ => MTLBlend.TopologyTriangle,
	};

	/// <summary>A comparison's <c>MTLCompareFunction</c> (the values match Vulkan's).</summary>
	public static nint Compare( CompareFunction compare ) => (nint)compare;

	/// <summary>A stencil operation's <c>MTLStencilOperation</c> (the values match Vulkan's).</summary>
	public static nint Stencil( StencilOp op ) => (nint)op;

	/// <summary>A blend factor's <c>MTLBlendFactor</c>: Metal numbers them in another order.</summary>
	public static nint Blend( BlendFactor factor ) => factor switch
	{
		BlendFactor.Zero => MTLBlend.Zero,
		BlendFactor.One => MTLBlend.One,
		BlendFactor.SourceColor => MTLBlend.SourceColor,
		BlendFactor.OneMinusSourceColor => MTLBlend.OneMinusSourceColor,
		BlendFactor.DestinationColor => MTLBlend.DestinationColor,
		BlendFactor.OneMinusDestinationColor => MTLBlend.OneMinusDestinationColor,
		BlendFactor.SourceAlpha => MTLBlend.SourceAlpha,
		BlendFactor.OneMinusSourceAlpha => MTLBlend.OneMinusSourceAlpha,
		BlendFactor.DestinationAlpha => MTLBlend.DestinationAlpha,
		BlendFactor.OneMinusDestinationAlpha => MTLBlend.OneMinusDestinationAlpha,
		_ => MTLBlend.One,
	};

	/// <summary>A blend operation's <c>MTLBlendOperation</c> (the values match Vulkan's).</summary>
	public static nint BlendOperation( BlendOp op ) => (nint)op;

	/// <summary>A blend state's colour write mask: its bits are R, G, B, A from the low bit; <see cref="BlendState.NoChannels"/> writes none.</summary>
	public static nint WriteMask( in BlendState blend )
	{
		if ( (blend.WriteMask & BlendState.NoChannels) != 0 ) return MTLBlend.MaskNone;
		var mask = blend.WriteMask == 0 ? 0xF : blend.WriteMask;
		nint result = 0;
		if ( (mask & 1) != 0 ) result |= MTLBlend.MaskRed;
		if ( (mask & 2) != 0 ) result |= MTLBlend.MaskGreen;
		if ( (mask & 4) != 0 ) result |= MTLBlend.MaskBlue;
		if ( (mask & 8) != 0 ) result |= MTLBlend.MaskAlpha;
		return result;
	}

	/// <summary>A cull mode's <c>MTLCullMode</c> (the values match Vulkan's).</summary>
	public static nint Cull( CullMode mode ) => (nint)mode;

	/// <summary>A sampler address mode's <c>MTLSamplerAddressMode</c>.</summary>
	public static nint Address( AddressMode mode ) => mode switch
	{
		AddressMode.Mirror => MTLSampler.AddressMirrorRepeat,
		AddressMode.Clamp => MTLSampler.AddressClampToEdge,
		AddressMode.Border => MTLSampler.AddressClampToBorderColor,
		_ => MTLSampler.AddressRepeat,
	};

	/// <summary>A texture dimension's <c>MTLTextureType</c>, for a texture of <paramref name="samples"/> samples.</summary>
	public static nint TextureType( TextureDimension dimension, int samples ) => samples > 1
		? (dimension == TextureDimension.Texture2DArray ? MTLTextureType.Type2DMultisampleArray : MTLTextureType.Type2DMultisample)
		: dimension switch
		{
			TextureDimension.Texture2DArray => MTLTextureType.Type2DArray,
			TextureDimension.TextureCube => MTLTextureType.TypeCube,
			TextureDimension.TextureCubeArray => MTLTextureType.TypeCubeArray,
			TextureDimension.Texture3D => MTLTextureType.Type3D,
			_ => MTLTextureType.Type2D,
		};
}
