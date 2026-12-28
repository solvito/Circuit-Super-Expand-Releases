using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // Owner authority is separate from the invitation shared with every racer.
    public static class PrivateScenarioProof
    {
        public const int MaximumBytes=131072;
        public static string Create(string ownerKey,string roomId,string playerId,long sequence,byte[] nativePayload)
        {return CreateWithDomain("CSE-NATIVE-SCENARIO-1",ownerKey,roomId,playerId,sequence,nativePayload);}
        public static string CreateDraft(string ownerKey,string roomId,string playerId,long sequence,byte[] nativePayload)
        {return CreateWithDomain("CSE-NATIVE-LOBBY-DRAFT-1",ownerKey,roomId,playerId,sequence,nativePayload);}
        private static string CreateWithDomain(string domain,string ownerKey,string roomId,string playerId,long sequence,byte[] nativePayload)
        {
            if(!PrivateRoomTicket.IsHex(ownerKey,64)||!PrivateRoomTicket.IsHex(roomId,32)||!PrivateRoomTicket.IsHex(playerId,32)
                ||sequence<=0||nativePayload==null||nativePayload.Length==0||nativePayload.Length>MaximumBytes)
                throw new ArgumentException("Invalid native scenario authorization.");
            var key=new byte[32];for(int i=0;i<32;i++)key[i]=Convert.ToByte(ownerKey.Substring(i*2,2),16);
            string digest;
            using(var sha=SHA256.Create())digest=BitConverter.ToString(sha.ComputeHash(nativePayload)).Replace("-","").ToLowerInvariant();
            var bytes=Encoding.ASCII.GetBytes(domain+"\n"+roomId+"\n"+playerId+"\n"+sequence.ToString(CultureInfo.InvariantCulture)+"\n"+digest);
            using(var hmac=new HMACSHA256(key))return BitConverter.ToString(hmac.ComputeHash(bytes)).Replace("-","").ToLowerInvariant();
        }
    }
}
