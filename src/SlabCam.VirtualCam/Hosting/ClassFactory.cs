namespace SlabCam.VirtualCam.Hosting;

[GeneratedComClass]
public sealed partial class ClassFactory : IClassFactory
{
    HRESULT IClassFactory.CreateInstance(
        nint aggregationRequest, // pUnkOuter
        in Guid requestedInterfaceId,
        out nint interfaceOutObject // ppvOut
    )
    {
        if (aggregationRequest != 0)
        {
            // We dont allow aggregation
            interfaceOutObject = 0;
            return Constants.CLASS_E_NOAGGREGATION;
        }

        try
        {
            var activator = new VirtualCamActivator();
            nint unk = DirectN.Extensions.Com.ComObject.GetOrCreateComInstance(
                activator,
                requestedInterfaceId
            );
            interfaceOutObject = unk;
            HRESULT hr = unk == 0 ? Constants.E_NOINTERFACE : Constants.S_OK;

            return hr;
        }
        catch (Exception ex)
        {
            interfaceOutObject = 0;

            return ex.HResult;
        }
    }

    /// <summary>
    /// Returns okay because <c>DllCanUnloadNow</c> in ComHosting always returns false
    /// if we are gonna have proper unloading both need to change
    /// </summary>
    HRESULT IClassFactory.LockServer(BOOL fLock)
    {
        return Constants.S_OK;
    }
}
