using MediatR;
using MijnThuis.Contracts.Solar;
using MijnThuis.DataAccess.Repositories;

namespace MijnThuis.Application.Solar.Queries;

public class GetManualBatteryChargeQueryHandler : IRequestHandler<GetManualBatteryChargeQuery, GetManualBatteryChargeResponse>
{
    private readonly IFlagRepository _flagRepository;

    public GetManualBatteryChargeQueryHandler(
        IFlagRepository flagRepository)
    {
        _flagRepository = flagRepository;
    }

    public async Task<GetManualBatteryChargeResponse> Handle(GetManualBatteryChargeQuery request, CancellationToken cancellationToken)
    {
        var flag = await _flagRepository.GetManualHomeBatteryChargeFlag();

        return new GetManualBatteryChargeResponse
        {
            IsCharging = flag.ShouldCharge && flag.ChargeUntil > DateTime.Now,
            ChargeUntil = flag.ChargeUntil
        };
    }
}
