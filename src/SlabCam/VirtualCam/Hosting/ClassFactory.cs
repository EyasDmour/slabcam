namespace SlabCam.VirtualCam.Hosting;

[GeneratedComClass]
public sealed partial class ClassFactory : IClassFactory
{
    HRESULT IClassFactory.CreateInstance(nint pUnkOuter, in Guid riid, out nint ppvObject)
    {
        if (pUnkOuter != 0)
        {
            ppvObject = 0;

            return Constants.CLASS_E_NOAGGREGATION;
        }

        try
        {
            var activator = new VirtualCamActivator();
            nint unk = DirectN.Extensions.Com.ComObject.GetOrCreateComInstance(activator, riid);
            ppvObject = unk;
            HRESULT hr = unk == 0 ? Constants.E_NOINTERFACE : Constants.S_OK;

            return hr;
        }
        catch (Exception ex)
        {
            ppvObject = 0;

            return ex.HResult;
        }
    }

    HRESULT IClassFactory.LockServer(BOOL fLock)
    {
        return Constants.S_OK;
    }
}
