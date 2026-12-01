using System;
using System.Linq;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;
using static UnityEngine.GraphicsBuffer;
namespace ProceduralRender.DrawOptimizer{
	[Serializable]
	public class DrawOptimizer{
		public ComputeShader shader;
		public string cullAndLODKernelName = "CullAndSelectLOD";
		//=========================
		// External Dependencies
		//=========================
		[HideInInspector] public LODGroup[] lodGroups;
		[HideInInspector] public GraphicsBuffer transforms;
		//=========================
		// General
		//=========================
		[HideInInspector] public Mesh combinedMesh;
		[HideInInspector] public IndirectDrawIndexedArgs[] indirectData;
		[HideInInspector] public RenderParams[] renderParams;
		[HideInInspector] public GraphicsBuffer indirectBuffer;
		[HideInInspector] public GraphicsBuffer computeGlobals;
		[HideInInspector] public GraphicsBuffer frustumPlanes;
		[HideInInspector] public GraphicsBuffer geometricError;
		[HideInInspector] public GraphicsBuffer visibleOffsets;
		[HideInInspector] public GraphicsBuffer visibleCounters;
		[HideInInspector] public GraphicsBuffer lodMetadata;
		[HideInInspector] public GraphicsBuffer lodThresholds;
		[HideInInspector] public bool externalGeometricError;
		[HideInInspector] public int cullAndLODKernel => this.shader.FindKernel(this.cullAndLODKernelName);
		public void ProcessAssets(LODGroup[] lodGroups,GraphicsBuffer geometricError=null){
			this.lodGroups = lodGroups;
			var assetCount = this.lodGroups.Length;
			var lodCounts = this.lodGroups.Select(x=>x.lodCount).ToArray();
			var meshCount = lodCounts.Sum();
			this.externalGeometricError = geometricError != null;
			this.indirectData = new IndirectDrawIndexedArgs[meshCount];
			this.renderParams = new RenderParams[meshCount];
			this.indirectBuffer = new(Target.IndirectArguments|Target.Structured,meshCount,IndirectDrawIndexedArgs.size){name = "DrawOptimizer.indirectBuffer"};
			this.geometricError = geometricError ?? new(Target.Structured,meshCount,sizeof(float)){name = "DrawOptimizer.geometricError"};
			this.lodMetadata = new(Target.Structured,UsageFlags.LockBufferForWrite,assetCount,Marshal.SizeOf<LODMetadata>()){name = "DrawOptimizer.lodMetadata"};
			this.lodThresholds = new(Target.Structured,UsageFlags.LockBufferForWrite,meshCount,Marshal.SizeOf<float>()){name = "DrawOptimizer.lodThresholds"};
			var lodList = new LOD[meshCount];
			var meshes = new CombineInstance[meshCount];
			var lodOffset = assetCount;
			var lodMetadata = this.lodMetadata.LockBufferForWrite<LODMetadata>(0,this.lodMetadata.count).AsSpan();
			lodMetadata[0].commandOffset = 0;
			for(var asset = 0;asset < assetCount;asset += 1){
				var lods = this.lodGroups[asset].GetLODs();
				lodList[asset] = lods[0];
				lodMetadata[asset].commandOffset = asset == 0 ? assetCount : lodOffset;
				lodMetadata[asset].count = lods.Length;
				for(var lod = 1;lod < lods.Length;lod += 1){
					lodList[lodOffset + lod - 1] = lods[lod];
				}
				lodOffset += lodCounts[asset] - 1;
			}
			this.lodMetadata.UnlockBufferAfterWrite<LODMetadata>(this.lodMetadata.count);
			var lodThresholds = this.lodThresholds.LockBufferForWrite<float>(0,this.lodThresholds.count).AsSpan();
			var geometricErrorData = new float[meshCount];
			for(var index = 0;index < meshCount;index += 1){
				var mesh = meshes[index].mesh = lodList[index].renderers[0].GetComponent<MeshFilter>().sharedMesh;
				lodThresholds[index] = lodList[index].screenRelativeTransitionHeight;
				if(!this.externalGeometricError){
					geometricErrorData[index] = mesh.bounds.extents.magnitude;
				}
				this.renderParams[index] = new(lodList[index].renderers[0].sharedMaterial);
			}
			this.lodThresholds.UnlockBufferAfterWrite<float>(this.lodThresholds.count);
			if(!this.externalGeometricError){this.geometricError.SetData(geometricErrorData);}
			this.combinedMesh = new();
			this.combinedMesh.CombineMeshes(meshes,false,false,false);
			for(var index = 0;index < this.indirectData.Length;index += 1){
				this.indirectData[index].indexCountPerInstance = this.combinedMesh.GetIndexCount(index);
				this.indirectData[index].startIndex = this.combinedMesh.GetIndexStart(index);
				this.indirectData[index].baseVertexIndex = this.combinedMesh.GetBaseVertex(index);
			}
		}
		public void SetupDispatches(GraphicsBuffer transforms,Bounds worldBounds){
			this.transforms = transforms;
			var baseInstance = (uint)this.transforms.count;
			var lodMetadata = new LODMetadata[this.lodMetadata.count];
			this.lodMetadata.GetData(lodMetadata);
			for(var drawIndex = 0;drawIndex < this.lodGroups.Length;drawIndex += 1){
				var (commandOffset,lodCount) = (lodMetadata[drawIndex].commandOffset,lodMetadata[drawIndex].count);
				var instanceCount = this.indirectData[drawIndex].instanceCount;
				for(var lod = 0;lod < lodCount - 1;lod += 1){
					this.indirectData[commandOffset + lod].startInstance = baseInstance;
					baseInstance += instanceCount;
				}
			}
			var visibleOffsetsCount = this.transforms.count + (int)baseInstance;
			this.computeGlobals = new(Target.Constant,UsageFlags.LockBufferForWrite,1,Marshal.SizeOf<ComputeGlobals>()){name = "DrawOptimizer.globals"};
			this.frustumPlanes = new(Target.Structured,UsageFlags.LockBufferForWrite,6,Marshal.SizeOf<Plane>()){name = "DrawOptimizer.frustumPlanes"};
			this.visibleOffsets = new(Target.Structured,visibleOffsetsCount,sizeof(uint)){name = "DrawOptimizer.visibleOffsets"};
			this.visibleCounters = new(Target.Structured,this.indirectBuffer.count,sizeof(uint)){name = "DrawOptimizer.visibleOffsetCounters"};
			var kernel = this.cullAndLODKernel;
			this.shader.SetConstantBuffer("Globals",this.computeGlobals,0,Marshal.SizeOf<ComputeGlobals>());
			this.shader.SetBuffer(kernel,"frustumPlanes",this.frustumPlanes);
			this.shader.SetBuffer(kernel,"geometricError",this.geometricError);
			this.shader.SetBuffer(kernel,"lodMetadata",this.lodMetadata);
			this.shader.SetBuffer(kernel,"lodThresholds",this.lodThresholds);
			this.shader.SetBuffer(kernel,"transforms",this.transforms);
			this.shader.SetBuffer(kernel,"indirectBuffer",this.indirectBuffer);
			this.shader.SetBuffer(kernel,"visibleOffsets",this.visibleOffsets);
			this.shader.SetBuffer(kernel,"visibleCounters",this.visibleCounters);
			for(var index = 0;index < this.renderParams.Length;index += 1){
				this.renderParams[index].worldBounds = worldBounds;
				this.renderParams[index].material.SetBuffer("transforms",this.transforms);
				this.renderParams[index].material.SetBuffer("visibleOffsets",this.visibleOffsets);
				this.renderParams[index].receiveShadows = true;
				this.renderParams[index].shadowCastingMode = ShadowCastingMode.Off;
			}
		}
		public void DispatchCompute(){
			var camera = Camera.main;
			var globals = this.computeGlobals.LockBufferForWrite<ComputeGlobals>(0,this.computeGlobals.count).AsSpan();
			globals[0].cameraPosition = camera.transform.position;
			globals[0].screenHeight = Screen.height;
			globals[0].processedFOV = 2 * Mathf.Tan(camera.fieldOfView * Mathf.Deg2Rad * 0.5f);
			this.computeGlobals.UnlockBufferAfterWrite<ComputeGlobals>(this.computeGlobals.count);
			var frustumPlanes = this.frustumPlanes.LockBufferForWrite<Plane>(0,this.frustumPlanes.count).AsSpan();
			GeometryUtility.CalculateFrustumPlanes(camera,frustumPlanes);
			this.frustumPlanes.UnlockBufferAfterWrite<Plane>(this.frustumPlanes.count);
			this.indirectBuffer.SetData(this.indirectData);
			this.visibleCounters.SetData(new int[this.visibleCounters.count]);
			this.shader.GetKernelThreadGroupSizes(this.cullAndLODKernel,out var threadsX,out var threadsY,out var threadsZ);
			var objectCount = this.lodGroups.Length;
			for(var index = 0;index < objectCount;index += 1){
				if(this.indirectData[index].instanceCount < 1){continue;}
				this.shader.SetInt("drawID",index);
				this.shader.SetInt("totalThreads",(int)this.indirectData[index].instanceCount);
				this.shader.Dispatch(this.cullAndLODKernel,Mathf.CeilToInt((float)this.indirectData[index].instanceCount / threadsX),(int)threadsY,(int)threadsZ);
			}
		}
		public void Cleanup(){
			this.indirectBuffer?.Release();
			if(!this.externalGeometricError){this.geometricError?.Release();}
			this.visibleOffsets?.Release();
			this.visibleCounters?.Release();
			this.computeGlobals?.Release();
			this.lodMetadata?.Release();
			this.lodThresholds?.Release();
			this.frustumPlanes?.Release();
		}
	}
	public struct ComputeGlobals{
		public Vector3 cameraPosition;
		public int screenHeight;
		public float processedFOV;
	}
	public struct LODMetadata{
		public int commandOffset;
		public int count;
	}
}