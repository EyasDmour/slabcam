namespace SlabCam.VirtualCam.Hosting;

[GeneratedComClass]
public sealed partial class ClassFactory : IClassFactory
{
    HRESULT IClassFactory.CreateInstance(nint pUnkOuter, in Guid riid, out nint ppvObject)
    {
        DiagLog.Info("ClassFactory", $"CreateInstance pUnkOuter=0x{pUnkOuter:X} riid={riid:B}");
        if (pUnkOuter != 0)
        {
            ppvObject = 0;
            DiagLog.Warn("ClassFactory", "CreateInstance -> CLASS_E_NOAGGREGATION");
            return Constants.CLASS_E_NOAGGREGATION;
        }

        try
        {
            var activator = new VirtualCamActivator();
            nint unk = DirectN.Extensions.Com.ComObject.GetOrCreateComInstance(activator, riid);
            ppvObject = unk;
            HRESULT hr = unk == 0 ? Constants.E_NOINTERFACE : Constants.S_OK;
            DiagLog.Info("ClassFactory", $"CreateInstance -> hr=0x{hr.Value:X8} unk=0x{unk:X}");
            return hr;
        }
        catch (Exception ex)
        {
            ppvObject = 0;
            DiagLog.Error("ClassFactory", "CreateInstance threw exception", ex);
            return ex.HResult;
        }
    }

    HRESULT IClassFactory.LockServer(BOOL fLock)
    {
        DiagLog.Info("ClassFactory", $"LockServer fLock={fLock}");
        return Constants.S_OK;
    }
}
