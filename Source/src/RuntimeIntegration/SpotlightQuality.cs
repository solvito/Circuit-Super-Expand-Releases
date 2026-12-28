using System;
using System.Reflection;

namespace CircuitSuperExpand.RuntimeIntegration
{
    // Only the active night scene may borrow a disabled additional-light setting.
    // A player can replace the URP asset even when the race clock stays fixed.
    internal sealed class SpotlightQuality
    {
        private object pipeline, previous, applied;
        private int quality;
        private FieldInfo mode;

        internal void Sync(object current,int level)
        {
            if (ReferenceEquals(pipeline,current) && level==quality) return;
            Release();
            quality=level;
            pipeline=current;
            if (pipeline==null) return;
            mode=pipeline.GetType().GetField("m_AdditionalLightsRenderingMode",BindingFlags.Instance|BindingFlags.NonPublic);
            if (mode==null || !mode.FieldType.IsEnum || !Enum.IsDefined(mode.FieldType,"PerPixel")) return;
            var value=mode.GetValue(pipeline);
            if (value.ToString()!="Disabled") return;
            applied=Enum.Parse(mode.FieldType,"PerPixel");
            mode.SetValue(pipeline,applied);
            previous=value;
        }

        internal object Mode => mode?.GetValue(pipeline);

        internal void Release()
        {
            if (previous!=null && Equals(Mode,applied)) mode.SetValue(pipeline,previous);
            previous=applied=pipeline=null;
            mode=null;
        }
    }

    // The race preset can clip shadows closer than the chase camera itself.
    // Cover the 84 m camera boom, upcoming road and the pipeline fade band.
    // Keep disabled settings, longer ranges and player changes intact.
    internal sealed class GradeShadowRange
    {
        private const float Range=120f;
        private object pipeline;
        private int quality;
        private PropertyInfo distance;
        private float previous;

        internal void Sync(object current,int level)
        {
            if (ReferenceEquals(current,pipeline) && level==quality) return;
            Release();
            pipeline=current;
            quality=level;
            if (current==null) return;
            var prop=current.GetType().GetProperty("shadowDistance",BindingFlags.Public|BindingFlags.Instance);
            if (prop==null || !prop.CanRead || !prop.CanWrite || prop.PropertyType!=typeof(float)) return;
            previous=(float)prop.GetValue(current);
            if (!(previous>0 && previous<Range)) return;
            distance=prop;
            prop.SetValue(current,Range);
        }

        internal void Release()
        {
            if (distance!=null && (float)distance.GetValue(pipeline)==Range)
                distance.SetValue(pipeline,previous);
            distance=null;
            pipeline=null;
        }
    }
}
