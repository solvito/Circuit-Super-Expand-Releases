using UnityEngine;
using Shapes;

namespace CircuitSuperExpand.RuntimeIntegration
{
    internal sealed class PitBoxHighlightVisual
    {
        internal readonly GameObject Root;
        private readonly Rectangle fill,outline;
        internal PitBoxHighlightVisual(Transform parent,float width,float height,Vector2 center)
        {
            Root=new GameObject("Your assigned pit stopping area");Root.transform.SetParent(parent,false);
            fill=Rectangle("Persistent stop-area fill",width,height,center,Shapes.Rectangle.RectangleType.HardSolid);
            outline=Rectangle("Persistent stop-area outline",width,height,center,Shapes.Rectangle.RectangleType.HardHollow);
            outline.Thickness=.12f;
        }
        private Rectangle Rectangle(string name,float width,float height,Vector2 center,Shapes.Rectangle.RectangleType type)
        {
            var obj=new GameObject(name);obj.transform.SetParent(Root.transform,false);
            obj.transform.localPosition=new Vector3(center.x,center.y,0);
            var rectangle=obj.AddComponent<Rectangle>();rectangle.Pivot=RectPivot.Center;
            rectangle.Width=width;rectangle.Height=height;rectangle.Type=type;
            rectangle.ScaleMode=Shapes.ScaleMode.Coordinate;
            return rectangle;
        }
        internal void Apply(Matrix4x4 local,int layer,Color color)
        {
            Root.transform.localPosition=local.MultiplyPoint3x4(Vector3.zero)+Vector3.up*.035f;
            Root.transform.localRotation=local.rotation;Root.transform.localScale=local.lossyScale;
            Root.layer=fill.gameObject.layer=outline.gameObject.layer=layer;
            color.a=.18f;fill.Color=color;color.a=.95f;outline.Color=color;
        }
        internal void Dispose(){if(Root!=null){Root.SetActive(false);Object.Destroy(Root);}}
    }
}
