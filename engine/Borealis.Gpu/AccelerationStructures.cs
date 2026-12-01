using System.Numerics;

namespace Borealis.Gpu;

/// <summary>Which level of the two level hierarchy an acceleration structure is.</summary>
public enum AccelerationStructureType
{
	/// <summary>Holds geometry: triangles or boxes.</summary>
	BottomLevel,

	/// <summary>Holds instances of bottom level structures, each with a transform. What shaders trace rays through.</summary>
	TopLevel,
}

/// <summary>How an acceleration structure is built.</summary>
[Flags]
public enum AccelerationBuildFlags
{
	/// <summary>Default.</summary>
	None = 0,

	/// <summary>It can be updated in place after the geometry or the instance transforms move, without a rebuild.</summary>
	AllowUpdate = 1,

	/// <summary>Its size can be asked for after it's built, and it copied compacted into a smaller structure.</summary>
	AllowCompaction = 2,

	/// <summary>Spend more time building for faster rays.</summary>
	PreferFastTrace = 4,

	/// <summary>Spend less time building for slower rays.</summary>
	PreferFastBuild = 8,
}

/// <summary>What a bottom level structure's geometry is made of.</summary>
public enum AccelerationGeometryType
{
	/// <summary>Triangles, indexed or not.</summary>
	Triangles,

	/// <summary>Axis aligned boxes, for geometry a shader intersects itself.</summary>
	Aabbs,
}

/// <summary>The position format of a triangle geometry's vertices.</summary>
public enum AccelerationVertexFormat
{
	/// <summary>Three 32 bit floats.</summary>
	Float3,

	/// <summary>Two 32 bit floats: z is 0.</summary>
	Float2,

	/// <summary>Four 16 bit floats, the fourth ignored.</summary>
	Half4,

	/// <summary>Two 16 bit floats: z is 0.</summary>
	Half2,

	/// <summary>Four 16 bit signed normalized integers, the fourth ignored.</summary>
	SNorm16x4,

	/// <summary>Two 16 bit signed normalized integers: z is 0.</summary>
	SNorm16x2,
}

/// <summary>The index format of a triangle geometry.</summary>
public enum AccelerationIndexType
{
	/// <summary>No indices: every three vertices make a triangle.</summary>
	None,

	/// <summary>16 bit indices.</summary>
	UInt16,

	/// <summary>32 bit indices.</summary>
	UInt32,
}

/// <summary>
/// One piece of a bottom level structure's geometry: triangles or boxes read from buffers when it's built
/// (<c>CommandList.BuildAccelerationStructure</c>). The same description gives a build's sizes
/// (<c>Device.GetAccelerationStructureSizes</c>), where only the counts, formats and strides count and no buffer is read.
/// </summary>
public struct AccelerationGeometry
{
	/// <summary>Triangles or boxes.</summary>
	public AccelerationGeometryType Type;

	/// <summary>Whether rays hit it without a shader getting to say no (the shader's ray query would otherwise see candidates).</summary>
	public bool Opaque;

	/// <summary>How many triangles or boxes.</summary>
	public int PrimitiveCount;

	/// <summary>Triangles: the vertex positions, and where the first one is.</summary>
	public BufferHandle Vertices;

	/// <summary>Triangles: byte offset of the first vertex in <see cref="Vertices"/>.</summary>
	public long VertexOffset;

	/// <summary>Triangles: bytes from one vertex to the next.</summary>
	public int VertexStride;

	/// <summary>Triangles: how many vertices the indices can name (or, without indices, <c>3 * <see cref="PrimitiveCount"/></c>); 0 takes what the primitives need.</summary>
	public int VertexCount;

	/// <summary>Triangles: the format of a position.</summary>
	public AccelerationVertexFormat VertexFormat;

	/// <summary>Triangles: the indices, if <see cref="IndexType"/> isn't <see cref="AccelerationIndexType.None"/>.</summary>
	public BufferHandle Indices;

	/// <summary>Triangles: byte offset of the first index in <see cref="Indices"/>.</summary>
	public long IndexOffset;

	/// <summary>Triangles: the indices' format.</summary>
	public AccelerationIndexType IndexType;

	/// <summary>Triangles: a buffer holding one 3x4 row major float matrix, as <see cref="AccelerationTransform"/>, applied to the vertices; none for no transform.</summary>
	public BufferHandle Transform;

	/// <summary>Triangles: byte offset of the matrix in <see cref="Transform"/>.</summary>
	public long TransformOffset;

	/// <summary>Boxes: the boxes, six floats each (min x y z, max x y z).</summary>
	public BufferHandle Boxes;

	/// <summary>Boxes: byte offset of the first box in <see cref="Boxes"/>.</summary>
	public long BoxOffset;

	/// <summary>Boxes: bytes from one box to the next, at least 24.</summary>
	public int BoxStride;
}

/// <summary>
/// A 3x4 row major matrix of floats, as Vulkan's <c>VkTransformMatrixKHR</c> and ray tracing APIs take an instance's transform:
/// the first three columns turn a point's coordinates and the fourth moves it.
/// </summary>
public struct AccelerationTransform
{
	/// <summary>Row 1.</summary>
	public float M11, M12, M13, M14;

	/// <summary>Row 2.</summary>
	public float M21, M22, M23, M24;

	/// <summary>Row 3.</summary>
	public float M31, M32, M33, M34;

	/// <summary>No change.</summary>
	public static AccelerationTransform Identity => new() { M11 = 1, M22 = 1, M33 = 1 };

	/// <summary>
	/// A matrix in <c>System.Numerics</c>'s layout (points are rows: <c>v * m</c>, the translation in <c>M41</c> to <c>M43</c>) as a
	/// transform of points.
	/// </summary>
	public static AccelerationTransform FromMatrix( in Matrix4x4 m ) => new()
	{
		M11 = m.M11, M12 = m.M21, M13 = m.M31, M14 = m.M41,
		M21 = m.M12, M22 = m.M22, M23 = m.M32, M24 = m.M42,
		M31 = m.M13, M32 = m.M23, M33 = m.M33, M34 = m.M43,
	};
}

/// <summary>How an instance treats triangles' facing and opacity.</summary>
[Flags]
public enum AccelerationInstanceFlags : uint
{
	/// <summary>Default.</summary>
	None = 0,

	/// <summary>Rays don't cull front or back facing triangles of this instance, whatever the ray's flags.</summary>
	TriangleFacingCullDisable = 1,

	/// <summary>Front and back facing swap.</summary>
	FlipFacing = 2,

	/// <summary>Every triangle is opaque.</summary>
	ForceOpaque = 4,

	/// <summary>No triangle is opaque.</summary>
	ForceNonOpaque = 8,
}

/// <summary>One instance of a bottom level structure in a top level structure.</summary>
public struct AccelerationInstance
{
	/// <summary>Places the structure's geometry in the world.</summary>
	public AccelerationTransform Transform;

	/// <summary>A number of the application's to read back from a hit (24 bits): <c>rayQueryGetIntersectionInstanceCustomIndex</c>.</summary>
	public uint CustomIndex;

	/// <summary>A ray hits it only if its mask has a bit in common with this.</summary>
	public byte Mask;

	/// <summary>Flags.</summary>
	public AccelerationInstanceFlags Flags;

	/// <summary>The bottom level structure; none for an instance that's never hit.</summary>
	public AccelerationStructureHandle Blas;

	/// <summary>An instance of <paramref name="blas"/> at <paramref name="transform"/>, hit by every ray.</summary>
	public static AccelerationInstance Of( AccelerationStructureHandle blas, in AccelerationTransform transform, uint customIndex = 0 ) => new()
	{
		Blas = blas,
		Transform = transform,
		CustomIndex = customIndex,
		Mask = 0xFF,
	};
}

/// <summary>How big an acceleration structure and the scratch memory its build needs are.</summary>
public readonly record struct AccelerationStructureSizes( long Size, long BuildScratchSize, long UpdateScratchSize );

/// <summary>An acceleration structure to make (<c>Device.CreateAccelerationStructure</c>).</summary>
public struct AccelerationStructureInfo
{
	/// <summary>Bottom or top level.</summary>
	public AccelerationStructureType Type;

	/// <summary>Its size in bytes: what <c>Device.GetAccelerationStructureSizes</c> says of what's built into it.</summary>
	public long Size;

	/// <summary>A name for debuggers.</summary>
	public string Name;
}
