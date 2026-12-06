namespace SlabCam.VirtualCam.Hosting;

[GeneratedComClass]
public partial class ClassFactory : IClassFactory
{
    HRESULT IClassFactory.CreateInstance(nint pUnkOuter, in Guid riid, out nint ppvObject)
    {
        if (pUnkOuter != 0)
        {
            ppvObject = 0;
            return Constants.CLASS_E_NOAGGREGATION;
        }

        var activator = new VirtualCamActivator();
        nint unk = DirectN.Extensions.Com.ComObject.GetOrCreateComInstance(activator, riid);
        ppvObject = unk;
        return unk == 0 ? Constants.E_NOINTERFACE : Constants.S_OK;
    }

    HRESULT IClassFactory.LockServer(BOOL fLock) => Constants.S_OK;
}
