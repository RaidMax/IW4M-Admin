/*********************************************************************************
 * This script is optional. It is for servers behind a Plulocity proxy, whose    *
 * agent provides plulocity_send and plulocity_receive. A server without the     *
 * agent cannot load it, so do not put it on any other.                          *
 *                                                                               *
 * It has the game interface exchange messages with IW4MAdmin as they come,      *
 * instead of dvars that are asked for several times a second. Nothing has to    *
 * be set for it: put it in the same folder as _integration_base.gsc.            *
 *********************************************************************************/

Init()
{
    thread Setup();
}

Setup()
{
    waittillframeend;

    level waittill( level.notifyTypes.sharedFunctionsInitialized );

    UseForBus( level.commonFunctions.getInboundData,  ::GetInboundData );
    UseForBus( level.commonFunctions.getOutboundData, ::GetOutboundData );
    UseForBus( level.commonFunctions.setInboundData,  ::SetInboundData );
    UseForBus( level.commonFunctions.setOutboundData, ::SetOutboundData );
    SetDvar( level.commonKeys.busMode, "messages" );
}

UseForBus( name, method )
{
    level.overrideMethods[name] = method;
    level.busMethods[name]      = method;
}

// messages wait in line, so there is always room for the next one
GetInboundData( location )
{
    return "";
}

SetInboundData( location, data )
{
    if ( data != "" )
    {
        plulocity_send( "iw4madmin", data );
    }
}

// undefined if there is none
GetOutboundData( location )
{
    return plulocity_receive( "iw4madmin" );
}

// it is gone from the line once it has been read
SetOutboundData( location, data )
{
}
